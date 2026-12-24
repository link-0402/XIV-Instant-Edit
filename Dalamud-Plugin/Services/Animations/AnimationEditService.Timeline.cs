using InstantEdit.Services.PenumbraMods;
using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.Animations;

/// <summary>
/// One clip's timeline as the Timeline window loaded it: the animation file, which of its
/// entries the clip is, and that entry's timeline. An expression's timeline is a TMB file of its
/// own instead (<see cref="Standalone"/>): <see cref="Resource"/> is that file, <see cref="Pap"/>
/// is empty and <see cref="EntryIndex"/> is -1. <see cref="Document"/> is null when the timeline
/// can't be edited, and <see cref="ReadOnlyReason"/> says why.
/// </summary>
internal sealed record AnimationTimelineSource(AnimationCapture Capture, bool Startup, AnimationClip Clip,
    AnimationResource Resource, byte[] Pap, int EntryIndex, byte[] Tmb, TimelineDocument? Document, string? ReadOnlyReason,
    ImmutableDictionary<string, TimelineEffectInfo>? Effects = null)
{
    /// <summary>The motion's length in seconds, as the game plays it.</summary>
    public float Seconds => Clip.Duration;

    /// <summary>The timeline is an expression's own TMB file, not part of the clip's PAP. Its length can't change.</summary>
    public bool Standalone => EntryIndex < 0;

    /// <summary>
    /// The length in frames of the face an expression plays, by motion name, as the collection
    /// resolves it: a mod's animated face is far longer than the vanilla pose the editor's lists
    /// know. Empty for every other clip.
    /// </summary>
    public ImmutableDictionary<string, int> OwnFrames =>
        Standalone && Clip.Name.Length > 0 && TimelineDocument.MotionFrames(Clip.Duration) is { } frames
            ? ImmutableDictionary<string, int>.Empty.Add(Clip.Name, frames)
            : ImmutableDictionary<string, int>.Empty;

    /// <summary>Effects that stop although the animation goes on, in <paramref name="document"/>; see <see cref="TimelineEffectCheck"/>.</summary>
    public ImmutableArray<TimelineEffectCheck.Problem> EffectProblems(TimelineDocument document) =>
        Effects is { Count: > 0 } effects ? TimelineEffectCheck.Find(document, effects, Clip.IsLoop) : [];

    /// <summary>The fingerprint of the clip's binding in <see cref="Pap"/>, the file as loaded; empty when unknown.</summary>
    public string FileFingerprint { get; init; } = string.Empty;

    /// <summary>
    /// <see cref="Clip"/>'s skeleton match was made for <see cref="Pap"/>, a file that isn't the one captured (after a save
    /// or an undo), so its tracks are the file's. The listener's matches are for the captured file and don't replace it.
    /// </summary>
    public bool FileMatched { get; init; }

    /// <summary>
    /// The motion bone layers apply to when it isn't the file's own: after the Timeline window saved
    /// layers into the file, the file as it was before, so the next save bakes the layers onto it again
    /// instead of onto the saved result. Null when the file's own motion is the base.
    /// </summary>
    public byte[]? BaseMotion { get; init; }

    /// <summary>The fingerprint of the clip's binding in <see cref="BaseMotion"/>.</summary>
    public string? BaseFingerprint { get; init; }

    /// <summary>The hash of <see cref="BaseMotion"/>.</summary>
    public string? BaseHash { get; init; }

    /// <summary>
    /// The race the loaded file's PAP header names, such as "c0101"; null for a header naming no
    /// human race and for an expression. A file whose motion is built for another race than its header names is
    /// read as that race (see <see cref="RaceFit.ReadAs"/>), which <see cref="RaceNote"/> then says.
    /// </summary>
    public string? FileModel { get; init; }

    /// <summary>The Timeline's line when the file is read as the race its motion is built for, not its header's; null otherwise.</summary>
    public string? RaceNote { get; init; }

    /// <summary>
    /// Whether the loaded file's PAP holds an animation other than this clip, its startup included: its header names
    /// their race too, so the clip can't be rebuilt for another (<see cref="AnimationBakeRules.RepairedModel"/>).
    /// </summary>
    public bool HoldsOthers { get; init; }

    /// <summary>The race and standard skeleton a save rebuilds the borrowed clip onto; null keeps its race.</summary>
    public RaceRebuild? Rebuild { get; init; }

    /// <summary>
    /// The race whose motion this clip is (Load as different race). While its <see cref="LoadedAs.DonorPath"/> is set, <see cref="BaseMotion"/> is
    /// that race's file and <see cref="Clip"/>, <see cref="EntryIndex"/>, <see cref="Tmb"/> and <see cref="FileModel"/> are its; <see cref="Resource"/>
    /// and <see cref="Pap"/> stay the actor's own file, which a save writes. Null for the actor's own motion.
    /// </summary>
    public LoadedAs? LoadedAs { get; init; }

    /// <summary>The Timeline's line about the race the clip was loaded as, or why it couldn't be; null when no other race was chosen.</summary>
    public string? AsRaceNote { get; init; }

    /// <summary>
    /// The attach overrides the file's mod had for it when loaded (see <see cref="ModMetadata.AttachOverrides"/>): the
    /// document's prop places start from them, and a place put back where the game has it removes them.
    /// </summary>
    public ImmutableArray<AtchManipulation> ModAttachOverrides { get => modAttachOverrides; init => modAttachOverrides = value.IsDefault ? [] : value; }

    private readonly ImmutableArray<AtchManipulation> modAttachOverrides = [];

    /// <summary>
    /// Each bending prop's motion as the file's mod held it when loaded, by slot set: what its As saved base starts from. Read once,
    /// so a later save or a running preview never changes it. Empty when the mod holds none.
    /// </summary>
    public ImmutableDictionary<ushort, PropBaseFile> PropBases { get => propBases; init => propBases = value ?? ImmutableDictionary<ushort, PropBaseFile>.Empty; }

    private readonly ImmutableDictionary<ushort, PropBaseFile> propBases = ImmutableDictionary<ushort, PropBaseFile>.Empty;

    /// <summary>
    /// The hash of each bending prop's slot weapon.pap as the file's mod held it when read, by slot set. Unlike
    /// <see cref="PropBases"/> it is never replaced by a motion kept from before a save: it says which saved state the mod is in, as
    /// <see cref="AnimationResource.Hash"/> does for the clip's own file, which a save of prop layers alone leaves unchanged.
    /// </summary>
    public ImmutableDictionary<ushort, string> PropFileHashes { get => propFileHashes; init => propFileHashes = value ?? ImmutableDictionary<ushort, string>.Empty; }

    private readonly ImmutableDictionary<ushort, string> propFileHashes = ImmutableDictionary<ushort, string>.Empty;

    /// <summary>
    /// The face an expression's timeline plays, loaded as a clip of its own PAP: what bone layers, Live and the face
    /// save work on. Null for every other source, and for an expression whose face can't be read (<see cref="FaceProblem"/>).
    /// </summary>
    public AnimationTimelineSource? Face { get; init; }

    /// <summary>Why an expression's face can't be edited (its file, its motion or its skeleton); null when it can, and for other sources.</summary>
    public string? FaceProblem { get; init; }

    /// <summary>The source bone layers apply to: <see cref="Face"/>, else this.</summary>
    public AnimationTimelineSource MotionTarget => Face ?? this;

    /// <summary>This source with <paramref name="change"/> made to <see cref="MotionTarget"/>: an expression's face, else itself.</summary>
    public AnimationTimelineSource WithMotionTarget(Func<AnimationTimelineSource, AnimationTimelineSource> change) =>
        Face is { } face ? this with { Face = change(face) } : change(this);

    /// <summary>
    /// <see cref="OwnFrames"/> as <paramref name="document"/> has them: the face a face session edits at its edited length,
    /// so Keep and its loops follow it.
    /// </summary>
    public ImmutableDictionary<string, int> EditedFrames(TimelineDocument? document) =>
        document?.Face is { } face && Standalone && Clip.Name.Length > 0 ? OwnFrames.SetItem(Clip.Name, face.Frames) : OwnFrames;

    /// <summary>The PAP whose motion the layers apply to: <see cref="BaseMotion"/>, else the file's own.</summary>
    public byte[] MotionSource => BaseMotion ?? Pap;

    /// <summary>
    /// The clip as found in <see cref="MotionSource"/>, with that binding's fingerprint. After a save or an undo the
    /// file read is no longer the one captured, so the capture's own fingerprint would refuse it.
    /// </summary>
    public AnimationClip MotionClip => BaseMotion != null ? Clip with { BindingFingerprint = BaseFingerprint ?? string.Empty }
        : FileFingerprint.Length > 0 && FileFingerprint != Clip.BindingFingerprint ? Clip with { BindingFingerprint = FileFingerprint }
        : Clip;

    /// <summary>
    /// This source with <paramref name="replacement"/>, a motion from Blender, as the motion it edits: everything
    /// that reads the base motion (decode, Live, preview, save) then reads it. This source itself without one. An
    /// expression's goes onto its <see cref="Face"/>.
    /// </summary>
    public AnimationTimelineSource WithReplacement(MotionReplacement? replacement) =>
        replacement == null ? this
        : Face is { } face ? this with { Face = face.WithReplacement(replacement) }
        : this with { BaseMotion = replacement.Pap, BaseFingerprint = replacement.Fingerprint, BaseHash = replacement.Hash };
}

/// <summary>
/// An edited clip, built and checked: the file it replaces (the animation, or an expression's
/// timeline), its new bytes and the motion's fingerprint; with the attach overrides its placed props need (see
/// <see cref="TimelinePropPlaces.Manipulations"/>) when built for a save.
/// </summary>
internal sealed record AnimationTimelineBuild(string GamePath, byte[] Bytes, string BindingFingerprint)
{
    public ImmutableArray<AtchManipulation> Manipulations { get => manipulations; init => manipulations = value.IsDefault ? [] : value; }

    private readonly ImmutableArray<AtchManipulation> manipulations = [];

    /// <summary>Files written beside the edited one, by game path: an expression's face PAP. Empty for every other build.</summary>
    public ImmutableDictionary<string, byte[]> Also { get; init; } = ImmutableDictionary<string, byte[]>.Empty;

    /// <summary>The save's line when its header was set to the race the motion is built for (see <see cref="BakedPap.Note"/>); null otherwise.</summary>
    public string? Note { get; init; }

    /// <summary>What its timeline was written from, so a preview can write it again with effects moved; null for a face's build.</summary>
    public TimelineEffectPlaces.Written? Written { get; init; }
}

/// <summary>
/// What a preview build's own job ended with, kept by the preview that started it (<see cref="AnimationEditService.PreviewTimeline"/>):
/// its failure's text as the service's status forms it, or null while it runs, once it ended well, when it was cancelled and when no job
/// started. Written inside the job, before the service reads idle, so the Poll that sees the service idle reads it; another job's failure
/// never reaches it, and the next job's start doesn't clear it.
/// </summary>
internal sealed class PreviewJobResult
{
    // Written on the job's thread, read on the framework thread.
    private volatile string? failed;

    /// <summary>The job's failure; null while it runs, after it ended well or was cancelled.</summary>
    public string? Failed => failed;

    /// <summary>
    /// Runs a preview build's <paramref name="work"/> for <paramref name="result"/> (none: as it is): a failure's text is kept, and the
    /// failure goes on to the service's own catch, which forms its status from the same exception. A cancelled build is no failure.
    /// </summary>
    public static async Task Watch(PreviewJobResult? result, Func<Task> work)
    {
        try { await work(); }
        catch (Exception e) when (result != null && e is not OperationCanceledException)
        {
            result.failed = e.InnerException?.Message ?? e.Message;
            throw;
        }
    }
}

internal sealed partial class AnimationEditService
{
    /// <summary>
    /// Reads the clip's animation file as the player's collection resolves it, and takes its
    /// timeline apart for editing. With <paramref name="asRace"/> (801 for c0801) the clip is read as that race plays it
    /// (see <see cref="LoadAsRaceAsync"/>). Nothing in game changes.
    /// </summary>
    public async Task<AnimationTimelineSource> LoadTimelineAsync(AnimationCapture capture, bool startup, CancellationToken token, ushort? asRace = null)
    {
        if (asRace is { } race)
            return await LoadAsRaceAsync(capture, startup, race, token);
        var clip = startup ? capture.Startup ?? throw new InvalidOperationException("No linked startup animation was found.") : capture.Clip;
        if (!startup && capture.ExpressionTimeline is { } expression)
            return await LoadExpressionTimelineAsync(capture, clip, expression.GamePath, token);
        var (resource, bytes) = await resources.ReadAsync(capture.CollectionId, clip.GamePath, token);
        var pap = new AnimationPap(bytes);
        var fileModel = pap.ModelType == 0 ? AnimationSkeletonIndex.ModelCode(pap.ModelId) : null;
        var holdsOthers = HoldsOthers(pap, clip.BindingIndex);
        var entry = pap.EntryIndex(clip.Name, clip.BindingIndex);
        var tmb = pap.TimelineBytes(entry);
        // What the loaded file's clip is called by fingerprint, and how long its motion lasts: after a save the game may play
        // either it or the clip as captured, and a save that cut or stretched the motion changed its length since the capture.
        var (fingerprint, seconds) = await framework.RunOnFrameworkThread(() =>
            (AnimationRuntime.InspectPap(bytes).GetValueOrDefault(clip.BindingIndex, string.Empty),
             AnimationRuntime.InspectPapDurations(bytes).TryGetValue(clip.BindingIndex, out var found) ? found : (float?)null));
        clip = FileLength(clip, seconds);
        // After a save or an undo the file isn't the one captured, whose match names the bones the old file tracked.
        var fileMatch = MatchesFile(clip, fingerprint, fileModel) ? await FileMatchAsync(capture, clip, bytes, fileModel, token) : null;
        if (fileMatch != null)
            clip = clip with { Resolution = fileMatch };
        // A header naming another race than the motion is built for: the file is read as the motion's race, so it isn't rebuilt from the wrong one.
        var readAs = await ReadAsAsync(capture, clip, bytes, resource.Hash, fingerprint, fileModel, holdsOthers, token);
        if (readAs is { } fitted)
            (clip, fileModel) = (clip with { Resolution = fitted.Resolution }, fitted.Model);
        var matched = fileMatch != null || readAs != null;
        TimelineDocument document;
        try
        {
            // The motion's own length: mods often keep a timeline header copied from another clip.
            document = TimelineConvert.Read(TmbFile.Parse(tmb), TimelineDocument.MotionFrames(clip.Duration));
        }
        catch (InvalidDataException error)
        {
            return new AnimationTimelineSource(capture, startup, clip, resource, bytes, entry, tmb, null, error.Message)
                { FileModel = fileModel, HoldsOthers = holdsOthers, FileMatched = matched };
        }
        (document, var overrides) = WithModPlaces(document, resource);
        document = await WithSlotSourcesAsync(capture.CollectionId, document, resource, token);
        (document, var propBases) = await WithPropBasesAsync(capture.CollectionId, document, resource, token);
        // A face opened on its own (Edit face) is held as long as an expression, or plays its own length.
        if (IsFaceCapture(capture))
            document = TimelineFace.OpenOwn(document, clip.Name, TimelineDocument.MotionFrames(clip.Duration) ?? 1, TimelineDocument.ExpressionLength);
        return new AnimationTimelineSource(capture, startup, clip, resource, bytes, entry, tmb, document, null,
            await EffectsAsync(capture.CollectionId, document, token))
        {
            FileFingerprint = fingerprint, FileMatched = matched, FileModel = fileModel, HoldsOthers = holdsOthers,
            ModAttachOverrides = overrides, RaceNote = readAs?.Note, PropBases = propBases,
            PropFileHashes = propBases.ToImmutableDictionary(held => held.Key, held => held.Value.Hash),
        };
    }

    /// <summary>
    /// Reads the clip as <paramref name="race"/> plays it (Load as different race): that race's file as the actor's collection gives it, so a mod
    /// there counts; its motion as the base the layers apply to and its timeline, matched to the skeleton of the race its header names, so the
    /// footer rebuilds it for the actor's race (<see cref="AnimationBones.AutomaticRebuild"/>). The actor's own file stays the one a save writes
    /// (see <see cref="AnimationTimelineSource.LoadedAs"/>). Once a save wrote that race's motion into it, the actor's file is read as saved; the
    /// actor's own clip comes with a note when that race can't stand in (see <see cref="RaceLoads.Plan"/>). Nothing in game changes.
    /// </summary>
    private async Task<AnimationTimelineSource> LoadAsRaceAsync(AnimationCapture capture, bool startup, ushort race, CancellationToken token)
    {
        var clip = startup ? capture.Startup ?? throw new InvalidOperationException("No linked startup animation was found.") : capture.Clip;
        var actor = AnimationSkeletonIndex.ModelFromPath(AnimationCatalog.BaseSkeleton(capture.LoadedResourcePaths));
        async Task<AnimationTimelineSource> Own(string? note) => (await LoadTimelineAsync(capture, startup, token)) with { AsRaceNote = note };
        if (!startup && capture.ExpressionTimeline != null || IsFaceCapture(capture))
            return await Own(RaceLoads.Plan(clip.GamePath, actor, race, true, false, null).Note);
        var (resource, bytes) = await resources.ReadAsync(capture.CollectionId, clip.GamePath, token);
        var plan = RaceLoads.Plan(clip.GamePath, actor, race, false, HoldsOthers(new AnimationPap(bytes), clip.BindingIndex), catalog.PapTable);
        if (plan.DonorPath is not { } path)
            return await Own(plan.Note);
        var model = $"c{race:D4}";
        await keptLayers.WaitAsync(token);
        // A save wrote this race's motion into the actor's file already: read as saved, so its edits aren't dropped for that race's file again.
        if (RaceLoads.SavedAs(Recovery, capture.CollectionId, startup, resource.GamePath, resource.Hash, model))
            return (await LoadTimelineAsync(capture, startup, token)) with { LoadedAs = new(model, actor!, null), AsRaceNote = RaceLoads.Saved(race) };
        AnimationResource donorResource;
        byte[] donor;
        try { (donorResource, donor) = await resources.ReadAsync(capture.CollectionId, path, token); }
        catch (FileNotFoundException) { return await Own(RaceLoads.Missing(race)); }
        AnimationPap donorPap;
        try { donorPap = new AnimationPap(donor); }
        catch (InvalidDataException) { return await Own(RaceLoads.Unusable(race)); }
        if (RaceLoads.DonorEntry(donorPap, clip.Name, clip.BindingIndex) is not { } entry)
            return await Own(RaceLoads.Unusable(race));
        var donorModel = AnimationSkeletonIndex.ModelCode(donorPap.ModelId)!;
        var (fingerprint, seconds, ownFingerprint) = await framework.RunOnFrameworkThread(() =>
            (AnimationRuntime.InspectPap(donor).GetValueOrDefault(clip.BindingIndex, string.Empty),
             AnimationRuntime.InspectPapDurations(donor).TryGetValue(clip.BindingIndex, out var found) ? found : (float?)null,
             AnimationRuntime.InspectPap(bytes).GetValueOrDefault(clip.BindingIndex, string.Empty)));
        var donorClip = FileLength(clip, seconds);
        // Matched afresh as the race its header names: never the skeleton the actor's own file was matched to.
        if (await FileMatchAsync(capture, donorClip with { Resolution = null }, donor, donorModel, token) is not { State: SkeletonResolutionState.Matched } match)
            return await Own(RaceLoads.NoSkeleton(race));
        donorClip = donorClip with { Resolution = match };
        var tmb = donorPap.TimelineBytes(entry);
        TimelineDocument document;
        try { document = TimelineConvert.Read(TmbFile.Parse(tmb), TimelineDocument.MotionFrames(donorClip.Duration)); }
        catch (InvalidDataException) { return await Own(RaceLoads.Unusable(race)); }
        // Props are placed and sourced for the actor's file, which a save writes.
        (document, var overrides) = WithModPlaces(document, resource);
        document = await WithSlotSourcesAsync(capture.CollectionId, document, resource, token);
        (document, var propBases) = await WithPropBasesAsync(capture.CollectionId, document, resource, token);
        return new AnimationTimelineSource(capture, startup, donorClip, resource, bytes, entry, tmb, document, null,
            await EffectsAsync(capture.CollectionId, document, token))
        {
            FileFingerprint = ownFingerprint, FileMatched = true, FileModel = donorModel,
            BaseMotion = donor, BaseFingerprint = fingerprint, BaseHash = donorResource.Hash,
            ModAttachOverrides = overrides, PropBases = propBases,
            PropFileHashes = propBases.ToImmutableDictionary(held => held.Key, held => held.Value.Hash),
            LoadedAs = new(model, actor!, path), AsRaceNote = RaceLoads.Fitted(race, RaceFit.Code(actor)!.Value),
        };
    }

    /// <summary>
    /// Whether the clip's skeleton is matched again for the file read, not taken from the capture: the file's binding
    /// (<paramref name="fingerprint"/>) isn't the captured one, or its header race (<paramref name="fileModel"/>) isn't the
    /// captured header's. A save that only set the header to the motion's race leaves the binding as it was, and the capture's
    /// match is for the old race.
    /// </summary>
    internal static bool MatchesFile(AnimationClip clip, string fingerprint, string? fileModel) =>
        fingerprint.Length > 0 && clip.BindingFingerprint.Length > 0 && fingerprint != clip.BindingFingerprint ||
        fileModel != null && clip.SourceIdentity?.PapModel is { } captured && captured != fileModel;

    // The body bone lengths ReadAsAsync measured, by file, binding and skeleton.
    private readonly MeasuredLengths measuredLengths = new();

    /// <summary>
    /// Whether a clip may be read as another race than its file's header names (<paramref name="fileModel"/>): a body clip on a
    /// base skeleton whose header names a playable race. Not when its file <paramref name="holdsOthers"/>
    /// (<see cref="AnimationTimelineSource.HoldsOthers"/>): the header names their race too, and a timeline save, which takes no
    /// startup along, keeps it (<see cref="AnimationBakeRules.ReadAsModel"/>), so the body plays as it does. The skeleton match isn't asked.
    /// </summary>
    internal static bool MayReadAs(AnimationCapture capture, AnimationClip clip, string? fileModel, bool holdsOthers) =>
        RaceFit.Code(fileModel) != null && !IsFaceCapture(capture) && clip.SkeletonPath.Contains("/skeleton/base/", StringComparison.Ordinal) && !holdsOthers;

    /// <summary>
    /// Whether <paramref name="opened"/> may still be read as another race once its skeleton match comes: a clip that may be
    /// (<see cref="MayReadAs"/>) opened before its match was in, so it opened under its header's race. Not one matched for its
    /// file (after a save or an undo), one read as another race already, nor one whose layers apply to a motion from before.
    /// </summary>
    internal static bool ReadsAsLater(AnimationTimelineSource opened) =>
        opened is { Document: not null, Standalone: false, FileMatched: false, RaceNote: null, BaseMotion: null } &&
        opened.Clip.Resolution?.State != SkeletonResolutionState.Matched &&
        MayReadAs(opened.Capture, opened.Clip, opened.FileModel, opened.HoldsOthers);

    /// <summary>
    /// <paramref name="opened"/>, a clip opened before its skeleton match came (<see cref="ReadsAsLater"/>), read as the race its
    /// motion is built for now that the match is in, as an open after the match reads it; null when its header's race stands.
    /// Nothing in game changes.
    /// </summary>
    public async Task<AnimationTimelineSource?> ReadAsLateAsync(AnimationTimelineSource opened, CancellationToken token) =>
        await ReadAsAsync(opened.Capture, opened.Clip, opened.Pap, opened.Resource.Hash, opened.FileFingerprint, opened.FileModel, opened.HoldsOthers,
            token) is { } fitted
            ? opened with { Clip = opened.Clip with { Resolution = fitted.Resolution }, FileModel = fitted.Model, RaceNote = fitted.Note, FileMatched = true }
            : null;

    /// <summary>
    /// <paramref name="current"/>, the open clip now, read as <paramref name="fitted"/> (<see cref="ReadAsLateAsync"/> of
    /// <paramref name="opened"/>) says: only the match, header race, note and file match that read set, so what changed since (a
    /// respawned actor, the same match heard again) stays. Null when it is another clip or file now, or matched to another skeleton than
    /// the one measured (a skeleton chosen since).
    /// </summary>
    internal static AnimationTimelineSource? WithLateReadAs(AnimationTimelineSource current, AnimationTimelineSource opened, AnimationTimelineSource fitted) =>
        current.Capture.Id == opened.Capture.Id && current.Startup == opened.Startup && current.Clip.GamePath == opened.Clip.GamePath &&
        current.Resource.Hash == opened.Resource.Hash &&
        (ReferenceEquals(current.Clip.Resolution, opened.Clip.Resolution) ||
         current.Clip.Resolution is { State: SkeletonResolutionState.Matched, Selected: { } now } &&
         opened.Clip.Resolution is { State: SkeletonResolutionState.Matched, Selected: { } measured } &&
         AnimationSkeletonIndex.SelectionId(now) == AnimationSkeletonIndex.SelectionId(measured))
            ? current with
            {
                Clip = current.Clip with { Resolution = fitted.Clip.Resolution }, FileModel = fitted.FileModel, RaceNote = fitted.RaceNote,
                FileMatched = fitted.FileMatched,
            }
            : null;

    /// <summary>
    /// For a body clip whose PAP header names a playable race (<paramref name="fileModel"/>) its motion isn't built for: the race
    /// it is built for (<see cref="RaceFit.ReadAs"/>), with the clip's skeleton matched as that race, as a file a save rebuilt for
    /// another race is (<see cref="FileMatchAsync"/>). Null when the header's race stands, or the motion can't be measured or matched:
    /// the clip then opens as before. <paramref name="fingerprint"/> is the clip's binding in <paramref name="bytes"/>, whose hash is
    /// <paramref name="fileHash"/>. A file that <paramref name="holdsOthers"/> is read as its header says (see <see cref="MayReadAs"/>).
    /// </summary>
    private async Task<(SkeletonResolution Resolution, string Model, string Note)?> ReadAsAsync(AnimationCapture capture, AnimationClip clip,
        byte[] bytes, string fileHash, string fingerprint, string? fileModel, bool holdsOthers, CancellationToken token)
    {
        if (!MayReadAs(capture, clip, fileModel, holdsOthers) || RaceFit.Code(fileModel) is not { } header ||
            clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
            return null;
        var work = Path.Combine(Path.GetTempPath(), "XIV Instant Edit motion", Guid.NewGuid().ToString("N"));
        try
        {
            if (await RaceRestsAsync(capture, token) is not { } races)
                return null;
            var skeleton = (await resources.ReadSkeletonAsync(capture.CollectionId, selected.Source, token)).Bytes;
            // The file read may not be the one captured (after a save or an undo): its own binding is measured.
            var measured = fingerprint.Length > 0 ? clip with { BindingFingerprint = fingerprint } : clip;
            // A file opened again (a reload, a save read back as it was) isn't sampled again.
            var key = MeasuredLengths.Key(fileHash, clip.BindingIndex, measured.BindingFingerprint, AnimationPap.Hash(skeleton));
            var lengths = await measuredLengths.GetOrMeasureAsync(key, () =>
            {
                Directory.CreateDirectory(work);
                return baker.MeasureAsync(bytes, skeleton, measured, capture, work, token);
            });
            if (RaceFit.ReadAs(lengths, header, races) is not { } race)
                return null;
            var pap = new AnimationPap(bytes);
            var model = $"c{race:D4}";
            // Matched on the header as it should read, so the skeleton, its standards and the character's rebuild are that race's.
            return await FileMatchAsync(capture, clip, pap.WithModel(race, pap.ModelType), model, token) is { State: SkeletonResolutionState.Matched } resolution
                ? (resolution, model, RaceFit.ReadAsNote(race)) : null;
        }
        // Measuring is a check: a motion it can't read must never keep the timeline from opening.
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Warning(e, $"Could not measure the motion of {clip.GamePath}.");
            return null;
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// <paramref name="clip"/>'s skeleton matched for <paramref name="bytes"/>, a file that isn't the one captured, keeping the
    /// skeleton it had while that still fits, unless a save rebuilt it for another race (<paramref name="fileModel"/>, its header's).
    /// A clip the window read as another race than its capture's gets that skeleton back there while it is read as that race again
    /// (<see cref="SkeletonChoices.ReadAsHolds"/>). Null when the match fails: the capture's match stays then.
    /// </summary>
    private async Task<SkeletonResolution?> FileMatchAsync(AnimationCapture capture, AnimationClip clip, byte[] bytes, string? fileModel, CancellationToken token)
    {
        var aliases = capture.ResourceAliases.ToDictionary(pair => pair.Key,
            pair => pair.Value.ToHashSet(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);
        // A Hyur skeleton kept for a file rebuilt onto Miqo'te gave a new motion Hyur bone lengths (in game 2026-11-17).
        var had = AnimationSkeletonIndex.KeepsSelection(clip.SourceIdentity?.PapModel, fileModel) && clip.Resolution?.Selected is { } selected
            ? AnimationSkeletonIndex.SelectionId(selected) : null;
        try
        {
            return await skeletons.ResolveAsync(capture.CollectionId, clip, bytes, capture.LoadedResourcePaths, aliases, had, token);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.Warning(e, $"Could not match the skeleton of {clip.GamePath} as saved.");
            return null;
        }
    }

    /// <summary>
    /// The attach overrides the mod a file comes from has for it (<see cref="ModMetadata.AttachOverrides"/>), for the
    /// races that play it, and <paramref name="document"/> with the prop places they make
    /// (<see cref="TimelinePropPlaces.FromOverrides"/>). None for a file of the game's, one without grouped props, or a
    /// mod whose meta can't be read.
    /// </summary>
    private (TimelineDocument Document, ImmutableArray<AtchManipulation> Overrides) WithModPlaces(TimelineDocument document, AnimationResource resource)
    {
        if (resource.ModRoot is not { } root || !document.Events.Any(e => e.Group != null && e.Magic is "C198" or "C043"))
            return (document, []);
        try
        {
            var races = PropRaces(resource.GamePath, catalog.PapTable, null);
            var overrides = ModMetadata.AttachOverrides(root, resource.GamePath, races);
            return (overrides.IsEmpty ? document : TimelinePropPlaces.FromOverrides(document, races, overrides, AtchTableOf, PropTypes), overrides);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            log.Warning(e, "Could not read the mod's prop attach overrides.");
            return (document, []);
        }
    }

    /// <summary>Whether <paramref name="pap"/> holds an entry bound to another animation than <paramref name="binding"/>.</summary>
    internal static bool HoldsOthers(AnimationPap pap, int binding) => pap.Entries.Any(entry => entry.Binding != binding);

    /// <summary>
    /// <paramref name="clip"/> as long as the file read says its motion lasts (<paramref name="seconds"/>), not as
    /// long as when it was captured: after a save that cut or stretched the motion the window reads the clip again
    /// from the same capture. Unchanged when the file's length is unknown.
    /// </summary>
    internal static AnimationClip FileLength(AnimationClip clip, float? seconds) =>
        seconds is { } length && float.IsFinite(length) && length > 0 && length != clip.Duration ? clip with { Duration = length } : clip;

    /// <summary>
    /// Reads the clip <paramref name="journal"/>'s edit saved, with that edit's bone layers back on the
    /// motion from before it (Edit again): saving them again replaces the edit's motion instead of stacking
    /// new layers onto it. Refused when the file changed since. Nothing in game changes.
    /// </summary>
    public async Task<AnimationTimelineSource> LoadTimelineAgainAsync(AnimationEditJournal journal, AnimationCapture capture,
        CancellationToken token)
    {
        if (EditAgainProblem(journal) is { } problem) throw new InvalidOperationException(problem);
        var loaded = await LoadTimelineAsync(capture, journal.Request.Timeline!.Startup, token);
        // The edit saved another race's motion: its next save says so too, so the file goes on reading as saved while that race is chosen.
        if (journal.Request.Timeline.AsRace is { } asRace &&
            AnimationSkeletonIndex.ModelFromPath(AnimationCatalog.BaseSkeleton(capture.LoadedResourcePaths)) is { } actor)
            loaded = loaded with { LoadedAs = new(asRace, actor, null), AsRaceNote = RaceFit.Code(asRace) is { } code ? RaceLoads.Saved(code) : null };
        if (loaded.Document == null)
            return loaded;
        return await WithEditAgainAsync(journal, loaded, token);
    }

    /// <summary>
    /// Reads the clip after an undo, as <paramref name="asRace"/> plays it when set (see <see cref="LoadTimelineAsync"/>). When its file is
    /// again exactly what an earlier layered edit saved, that edit's bone layers come back on the motion from before it, as Edit again brings them;
    /// otherwise, or when that motion can't be read, the clip comes as it is. Another race's motion read from its own file takes no layers back.
    /// </summary>
    public async Task<AnimationTimelineSource> LoadTimelineAfterUndoAsync(AnimationCapture capture, bool startup, CancellationToken token, ushort? asRace = null)
    {
        var loaded = await LoadTimelineAsync(capture, startup, token, asRace);
        if (loaded.LoadedAs is { DonorPath: not null })
            return loaded;
        var found = SavedLayersJournal(Recovery, loaded);
        if (found == null)
        {
            // Older than any record there already, so waited for only when none of those saved this file.
            await keptLayers.WaitAsync(token);
            found = SavedLayersJournal(Recovery, loaded);
        }
        if (found is not { } journal)
            return loaded;
        try { return await WithEditAgainAsync(journal, loaded, token); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log.Warning(e, "Could not bring back the bone layers of the edit the undone save went back to.");
            return loaded;
        }
    }

    /// <summary>
    /// The newest finished edit with bone layers that saved exactly <paramref name="current"/>'s file and
    /// can be edited again; null when there is none.
    /// </summary>
    internal static AnimationEditJournal? SavedLayersJournal(IEnumerable<AnimationEditJournal> recovery, AnimationTimelineSource current)
    {
        if (current.Document == null || current.MotionTarget.Standalone)
            return null;
        foreach (var journal in recovery)
            if (journal.Request.Capture.CollectionId == current.Capture.CollectionId && journal.Request.Timeline?.Startup == current.Startup &&
                EditAgainProblem(journal) == null && EditAgainFileProblem(journal, current) == null)
                return journal;
        return null;
    }

    /// <summary>
    /// The standard the newest finished edit that saved exactly <paramref name="current"/>'s file repaired it onto, for the
    /// clip's own race; null when no such edit did. A repair writes only the bones the clip moves, so a file repaired onto a
    /// bigger standard can read back as the smaller one: reopened, it is edited on the standard it was saved for.
    /// </summary>
    internal static SkeletonStandard? SavedRepair(IEnumerable<AnimationEditJournal> recovery, AnimationTimelineSource current)
    {
        if (current.Document == null || current.Standalone)
            return null;
        foreach (var journal in recovery)
            if (Repaired(journal) is { } target &&
                journal.Request.Capture.CollectionId == current.Capture.CollectionId && journal.Request.Timeline is { Face: null } edit &&
                edit.Startup == current.Startup && edit.EntryIndex == current.EntryIndex && Wrote(journal, current.Resource.GamePath, current.Resource.Hash))
                return target;
        return null;
    }

    /// <summary>
    /// <see cref="SavedRepair(IEnumerable{AnimationEditJournal}, AnimationTimelineSource)"/> for a listed clip, without reading its
    /// timeline: the standard the newest finished edit that saved the file <paramref name="capture"/>'s loop (or with
    /// <paramref name="startup"/> its startup) plays now repaired it onto.
    /// </summary>
    internal static SkeletonStandard? SavedRepair(IEnumerable<AnimationEditJournal> recovery, AnimationCapture capture, bool startup)
    {
        if ((startup ? capture.Startup : capture.Clip) is not { } clip || capture.Sources.FirstOrDefault(s => s.GamePath == clip.GamePath) is not { } file)
            return null;
        foreach (var journal in recovery)
            if (Repaired(journal) is { } target && journal.Request.Capture.CollectionId == capture.CollectionId &&
                journal.Request.Timeline is { Face: null } edit && edit.Startup == startup && Wrote(journal, file.GamePath, file.Hash))
                return target;
        return null;
    }

    /// <summary>The standard <paramref name="journal"/>, a finished timeline save, repaired its clip onto for the clip's own race; else null.</summary>
    private static SkeletonStandard? Repaired(AnimationEditJournal journal) =>
        journal is { State: "Completed", Request: { Operation: AnimationOperation.EditTimeline, RepairTarget: { } target, RepairModel: null } } ? target : null;

    /// <summary>
    /// Whether <paramref name="journal"/> wrote exactly that file at <paramref name="gamePath"/>: saved over it, or added it beside
    /// another, as a first wind-up adds its startup.
    /// </summary>
    private static bool Wrote(AnimationEditJournal journal, string gamePath, string hash) =>
        journal.Files.Any(f => (f.GamePath == gamePath || f.EveryMapping && !f.Twin) && f.AfterHash == hash);

    /// <summary><paramref name="loaded"/> with <paramref name="journal"/>'s layers back on its kept motion; throws when they can't come back.</summary>
    private async Task<AnimationTimelineSource> WithEditAgainAsync(AnimationEditJournal journal, AnimationTimelineSource loaded,
        CancellationToken token)
    {
        var edit = journal.Request.Timeline!;
        if (EditAgainFileProblem(journal, loaded) is { } changed) throw new IOException(changed);
        byte[] motion;
        try { motion = await File.ReadAllBytesAsync(Path.Combine(journals.DirectoryFor(journal.Id), MotionBaseName), token); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new IOException("The motion from before this edit is missing.");
        }
        if (AnimationPap.Hash(motion) != edit.MotionBaseHash) throw new IOException("The motion from before this edit is damaged.");
        var fingerprint = await framework.RunOnFrameworkThread(() =>
            AnimationRuntime.InspectPap(motion).GetValueOrDefault(loaded.Clip.BindingIndex, string.Empty));
        // The props' motion from before the edit, as kept: the file's bones are those of the slot skeleton the mod holds now.
        var propBases = ImmutableDictionary.CreateBuilder<ushort, PropBaseFile>();
        foreach (var (set, hash) in edit.PropBaseHashes ?? ImmutableDictionary<ushort, string>.Empty)
        {
            byte[] pap;
            try { pap = await File.ReadAllBytesAsync(Path.Combine(journals.DirectoryFor(journal.Id), PropBaseName(set)), token); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new IOException("The prop's motion from before this edit is unavailable.");
            }
            if (AnimationPap.Hash(pap) != hash) throw new IOException("The prop's motion from before this edit is unavailable.");
            if (loaded.PropBases.TryGetValue(set, out var held))
                propBases[set] = held with { Pap = pap, Hash = hash };
        }
        return WithSavedEdit(loaded, edit, motion, fingerprint, propBases.ToImmutable());
    }

    /// <summary>
    /// Reads an expression's timeline (chara/action/facial/pose/smile.tmb), a TMB file of its own.
    /// It has no motion to measure, so its length is its header's, or for an endless header (-1, as
    /// permanent-expression mods write) the vanilla expression length. The face it plays is read too, as a
    /// clip of its own PAP (<see cref="AnimationTimelineSource.Face"/>), anchored at its first face event; a face
    /// that can't be read leaves the timeline as it was, with <see cref="AnimationTimelineSource.FaceProblem"/> saying why.
    /// </summary>
    private async Task<AnimationTimelineSource> LoadExpressionTimelineAsync(AnimationCapture capture, AnimationClip clip, string gamePath,
        CancellationToken token)
    {
        var (resource, bytes) = await resources.ReadAsync(capture.CollectionId, gamePath, token);
        TimelineDocument document;
        int header;
        try
        {
            var file = TmbFile.Parse(bytes);
            header = file.Length;
            document = TimelineConvert.Read(file, TimelineDocument.ExpressionFrames(header)) with { Expression = true };
        }
        catch (InvalidDataException error)
        {
            return new AnimationTimelineSource(capture, false, clip, resource, [], -1, bytes, null, error.Message);
        }
        var (face, faceProblem) = await ExpressionFaceAsync(capture, token);
        if (face != null)
            document = TimelineFace.Open(document, FaceAnchor(document, clip.Name), TimelineDocument.MotionFrames(face.Clip.Duration) ?? 1,
                TimelineDocument.ExpressionFrames(header));
        return new AnimationTimelineSource(capture, false, clip, resource, [], -1, bytes, document, null,
            await EffectsAsync(capture.CollectionId, document, token)) { Face = face, FaceProblem = faceProblem };
    }

    /// <summary>
    /// What decides how long the effects the timeline's Async VFX entries start keep going, as the
    /// collection resolves them: their loops, a kill their own schedule sets, sounds that should
    /// loop but can't, and the copy that keeps them going. An effect that can't be read is left
    /// out, so it is never judged.
    /// </summary>
    private async Task<ImmutableDictionary<string, TimelineEffectInfo>> EffectsAsync(Guid collection,
        TimelineDocument document, CancellationToken token)
    {
        var effects = ImmutableDictionary.CreateBuilder<string, TimelineEffectInfo>(StringComparer.OrdinalIgnoreCase);
        // A sound counts as background music when it lasts at least one play of the motion.
        var motionSeconds = document.Length / (double)TimelineDocument.Fps;
        foreach (var path in document.Events.Where(e => e.Magic == "C173").Select(e => e.Path).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase) || !AnimationDependencies.SafeGamePath(path))
                continue;
            // The check is a hint: an effect it can't read must never keep the timeline from opening.
            try
            {
                var avfx = (await resources.ReadAsync(collection, path, token)).Bytes;
                var loops = AnimationDependencies.ReadVfxLoops(avfx);
                var endsAt = TimelineEffectFiles.EndsAt(avfx);
                double? soundSeconds = null;
                var sounds = new List<(string Path, byte[] Scd)>();
                foreach (var sound in AnimationDependencies.ReadVfxPaths(avfx).Sounds)
                {
                    if (!sound.EndsWith(".scd", StringComparison.OrdinalIgnoreCase) || !AnimationDependencies.SafeGamePath(sound))
                        continue;
                    try
                    {
                        var scd = (await resources.ReadAsync(collection, sound, token)).Bytes;
                        if (TimelineEffectFiles.UnloopedSeconds(scd, motionSeconds) is not { } seconds)
                            continue;
                        soundSeconds = Math.Max(soundSeconds ?? 0, seconds);
                        sounds.Add((sound, scd));
                    }
                    catch (Exception e) when (e is not OperationCanceledException) { log.Debug(e, $"Could not read {sound}, which {path} plays."); }
                }
                TimelineImport? looping = null;
                if (endsAt != null || sounds.Count > 0)
                    try { looping = TimelineEffectFiles.LoopingCopy(path, avfx, endsAt != null, sounds, motionSeconds); }
                    catch (InvalidDataException e) { log.Debug(e, $"Could not make a copy of {path} that keeps going."); }
                effects[path] = new TimelineEffectInfo(loops, endsAt, soundSeconds, looping);
            }
            catch (Exception e) when (e is not OperationCanceledException) { log.Debug(e, $"Could not read the effect {path}."); }
        }
        return effects.ToImmutable();
    }

    /// <summary>
    /// Reads the effect <paramref name="gamePath"/> as the collection resolves it, for the Timeline's
    /// effect editor (see <see cref="TimelineEffectLooks"/>). Nothing in game changes.
    /// </summary>
    public async Task<byte[]> ReadEffectAsync(Guid collection, string gamePath, CancellationToken token)
    {
        if (!gamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase) || !AnimationDependencies.SafeGamePath(gamePath))
            throw new InvalidDataException("This is not an effect the game can load.");
        return (await resources.ReadAsync(collection, gamePath, token)).Bytes;
    }

    /// <summary>
    /// Reads the sound <paramref name="gamePath"/> as the collection resolves it, for the Timeline's
    /// sound inspector (see <see cref="TimelineSoundEdits"/>): where it comes from and its bytes.
    /// Nothing in game changes.
    /// </summary>
    public async Task<(AnimationResource Resource, byte[] Bytes)> ReadSoundAsync(Guid collection, string gamePath, CancellationToken token)
    {
        if (!gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase) || !AnimationDependencies.SafeGamePath(gamePath))
            throw new InvalidDataException("This is not a sound the game can load.");
        return await resources.ReadAsync(collection, gamePath, token);
    }

    /// <summary>
    /// The own lengths in frames of the faces, blinks and lip shapes in expression library <paramref name="pack"/> of
    /// <paramref name="race"/>'s <paramref name="face"/> (chara/human/c0801/animation/f0002/nonresident/{pack}.pap), as
    /// <paramref name="collection"/> resolves it, by motion name; empty when it can't be read, and when the collection loads
    /// the game's own file (the catalog has those lengths). Nothing in game changes.
    /// </summary>
    public async Task<ImmutableDictionary<string, int>> FacePackFramesAsync(Guid collection, string race, string face, string pack,
        CancellationToken token)
    {
        if (!TmbFile.IsSafePackName(pack))
            return ImmutableDictionary<string, int>.Empty;
        try
        {
            var path = FacePackPath(race, face, pack);
            // A mod may replace a library the game has, with faces that move: only the game's own file needs no reading.
            if (string.Equals(await animationMods.ResolveAnimationPathAsync(collection, path), path, StringComparison.OrdinalIgnoreCase))
                return ImmutableDictionary<string, int>.Empty;
            var (_, bytes) = await resources.ReadAsync(collection, path, token);
            var entries = new AnimationPap(bytes).Entries;
            // Havok reads run on the framework thread.
            var seconds = await framework.RunOnTick(() =>
            {
                token.ThrowIfCancellationRequested();
                return AnimationRuntime.InspectPapDurations(bytes);
            }, cancellationToken: token);
            return FaceLibraryIndex.Frames(entries, seconds);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            log.Debug(e, $"Could not read the face lengths of {pack}.");
            return ImmutableDictionary<string, int>.Empty;
        }
    }

    /// <summary>The game path of expression library <paramref name="pack"/> for <paramref name="race"/>'s <paramref name="face"/>.</summary>
    public static string FacePackPath(string race, string face, string pack) => $"chara/human/{race}/animation/{face}/nonresident/{pack}.pap";

    /// <summary>
    /// Where the collection gets a sound's or effect's game path: a mod (by name), the game, or
    /// nowhere, as a music library's sound/lolo.scd is for people without that mod. Nothing in game changes.
    /// </summary>
    public async Task<(TimelinePathOrigin Origin, string? ModName)> PathOriginAsync(Guid collection, string gamePath, CancellationToken token)
    {
        try
        {
            var (resource, _) = await resources.ReadAsync(collection, gamePath, token);
            return (resource.ModName ?? resource.ModDirectory) is { } mod ? (TimelinePathOrigin.Mod, mod) : (TimelinePathOrigin.Game, null);
        }
        catch (FileNotFoundException)
        {
            return (TimelinePathOrigin.Missing, null);
        }
    }

    /// <summary>The native animation runtime, which the live motion display builds its uncompressed copies with.</summary>
    internal AnimationNative Native => native;

    /// <summary>
    /// Decodes the motion of the clip <paramref name="source"/> holds on the skeleton it was made for, or on
    /// its rebuild's: the unedited motion bone layers apply to, for the live GPose display and the bone panels.
    /// Nothing in game changes.
    /// </summary>
    public async Task<MotionClip> DecodeMotionAsync(AnimationTimelineSource source, Action<string> status, CancellationToken token)
    {
        source = source.MotionTarget;
        if (source.Standalone) throw new InvalidOperationException("An expression's face doesn't support bone layers yet.");
        var clip = source.Clip;
        if (clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
            throw new InvalidOperationException(clip.Resolution?.Reason ?? "Choose the skeleton this animation was made for first.");
        var skeleton = (await resources.ReadSkeletonAsync(source.Capture.CollectionId, selected.Source, token)).Bytes;
        var work = Path.Combine(Path.GetTempPath(), "XIV Instant Edit motion", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try { return await baker.DecodeAsync(source.MotionSource, skeleton, source.MotionClip, source.Capture, work, status, token, () => { }, source.Rebuild); }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Builds a motion from Blender (Motion from Blender) into the clip: <paramref name="read"/>, what Blender read,
    /// goes onto <paramref name="playing"/>, the motion as the timeline plays it now (see <see cref="BlenderMotion"/>),
    /// and is written in place of the clip's motion in <paramref name="source"/>'s motion source. Returns null, with
    /// nothing built, when that changes nothing for <paramref name="document"/>, the timeline as it was when the read
    /// began (see <see cref="BlenderMotion.ChangesNothing"/>). Nothing is saved and nothing in game changes.
    /// </summary>
    public async Task<MotionReplacement?> ReplaceMotionAsync(AnimationTimelineSource source, MotionClip playing, AnimationRead read,
        TimelineDocument document, Action<string> status, CancellationToken token)
    {
        source = source.MotionTarget;
        if (source.Standalone) throw new InvalidOperationException("An expression's face has no motion to replace.");
        // shortcut: the bake writes on the clip's own skeleton, not the rebuild's; teach ReplaceAsync the target to lift this.
        if (source.Rebuild != null) throw new InvalidOperationException("Blender motion can't be applied to a rebuilt or repaired clip yet. Choose Keep its own first.");
        var clip = source.Clip;
        if (clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
            throw new InvalidOperationException(clip.Resolution?.Reason ?? "Choose the skeleton this animation was made for first.");
        status("Building the motion");
        var (motion, report) = await Task.Run(() => BlenderMotion.Build(BlenderMotion.Fill(playing, read), read, clip.GamePath, clip.Name), token);
        if (BlenderMotion.ChangesNothing(report, motion.Duration, playing.Duration, document))
            return null;
        return await ReplaceMotionAsync(source, selected, motion, read.Action, read.Armature, report, ReplacementKind.Blender, status, token,
            playing: playing);
    }

    /// <summary>
    /// Starts the clip from scratch: <paramref name="playing"/>'s pose at timeline frame <paramref name="frame"/>
    /// held still for <paramref name="frames"/> frames, as the clip's motion (see <see cref="MotionHold.Still"/>).
    /// </summary>
    public async Task<MotionReplacement> HoldStillAsync(AnimationTimelineSource source, MotionClip playing, int frame, int frames,
        Action<string> status, CancellationToken token)
    {
        // A still face is one frame long; every other motion at least two.
        var face = source.Document?.Face != null;
        source = source.MotionTarget;
        if (source.Standalone) throw new InvalidOperationException("An expression's face has no motion to replace.");
        if (source.Rebuild != null) throw new InvalidOperationException("A still pose can't be applied to a rebuilt or repaired clip yet. Choose Keep its own first.");
        if (source.Clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
            throw new InvalidOperationException(source.Clip.Resolution?.Reason ?? "Choose the skeleton this animation was made for first.");
        status("Holding the pose");
        var motion = await Task.Run(() => MotionHold.Still(playing, frame, frames), token);
        return await ReplaceMotionAsync(source, selected, motion, StillPoseFrame(frame), "", null, ReplacementKind.Still, status, token,
            face ? 1 : TimelineDocument.MinLength, playing);
    }

    /// <summary>
    /// Mirror animation: <paramref name="playing"/>, the motion the clip's layers apply to, mirrored left to right by <paramref name="flip"/> as the
    /// clip's motion, at its length. Nothing is saved and nothing in game changes.
    /// </summary>
    public async Task<MotionReplacement> MirrorMotionAsync(AnimationTimelineSource source, MotionClip playing, MotionFlip flip,
        Action<string> status, CancellationToken token)
    {
        source = source.MotionTarget;
        if (source.Standalone) throw new InvalidOperationException("An expression's face has no motion to replace.");
        if (source.Rebuild != null) throw new InvalidOperationException("A rebuilt or repaired clip can't be mirrored yet. Choose Keep its own first.");
        if (source.Clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
            throw new InvalidOperationException(source.Clip.Resolution?.Reason ?? "Choose the skeleton this animation was made for first.");
        status("Mirroring the animation");
        var motion = await Task.Run(() => flip.Clip(playing, token), token);
        return await ReplaceMotionAsync(source, selected, motion, "", "", null, ReplacementKind.Mirrored, status, token, 1, playing);
    }

    /// <summary>What a neutral face's <see cref="MotionReplacement.Action"/> says.</summary>
    public const string NeutralFaceAction = "neutral face";

    /// <summary>
    /// Starts a face from the neutral face: <paramref name="playing"/>'s skeleton at rest held for <paramref name="frames"/>
    /// frames, as the face's motion, keeping its tracks and additive mode (see <see cref="MotionHold.Rest"/>).
    /// </summary>
    public async Task<MotionReplacement> NeutralFaceAsync(AnimationTimelineSource source, MotionClip playing, int frames,
        Action<string> status, CancellationToken token)
    {
        if (source.Document?.Face == null) throw new InvalidOperationException("Only a face can start from the neutral face.");
        source = source.MotionTarget;
        if (source.Clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
            throw new InvalidOperationException(source.Clip.Resolution?.Reason ?? "Choose the skeleton this face was made for first.");
        status("Setting the neutral face");
        var motion = await Task.Run(() => MotionHold.Still(playing, MotionHold.Rest(playing), 0, frames), token);
        return await ReplaceMotionAsync(source, selected, motion, NeutralFaceAction, "", null, ReplacementKind.Still, status, token, 1, playing);
    }

    /// <summary>What a still pose's <see cref="MotionReplacement.Action"/> says: the frame it was held from.</summary>
    public static string StillPoseFrame(int frame) => $"frame {frame}";

    /// <summary>
    /// Bakes <paramref name="motion"/> into the clip's PAP in place of its own motion; the replacement the
    /// document then holds. <paramref name="report"/> is what Blender changed, null for any other <paramref name="kind"/>.
    /// <paramref name="minFrames"/> is the shortest motion taken: 1 for a still face. The motion's body is measured against
    /// <paramref name="playing"/>'s, the motion it replaces, as a save's is (see <see cref="RaceFit.SavedModel"/>); without it a
    /// motion fitting no race is refused. The wind-up, built on its loop's skeleton for the loop's race, is not measured
    /// (<paramref name="measure"/> off).
    /// </summary>
    private async Task<MotionReplacement> ReplaceMotionAsync(AnimationTimelineSource source, SkeletonCandidate selected, MotionClip motion,
        string action, string armature, BlenderMotionReport? report, ReplacementKind kind, Action<string> status, CancellationToken token,
        int minFrames = TimelineDocument.MinLength, MotionClip? playing = null, bool measure = true)
    {
        var clip = source.Clip;
        if (TimelineDocument.MotionFrames(motion.Duration) is not { } frames || frames < minFrames || frames > TimelineDocument.MaxLength)
            throw new InvalidDataException(kind switch
            {
                ReplacementKind.Blender => "The Blender motion has too few or too many frames.",
                ReplacementKind.Mirrored => "The mirrored motion has too few or too many frames.",
                ReplacementKind.Appended => "The timeline would be too long.",
                _ => "The pose is held for too few or too many frames.",
            });
        var skeleton = (await resources.ReadSkeletonAsync(source.Capture.CollectionId, selected.Source, token)).Bytes;
        var races = measure && source.Rebuild == null ? await RaceRestsAsync(source.Capture, token) : null;
        var work = Path.Combine(Path.GetTempPath(), "XIV Instant Edit motion", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        BakedPap pap;
        // The public callers refuse a rebuilt source; the wind-up's has the motion on its rebuild's skeleton.
        try
        {
            pap = await baker.ReplaceAsync(source.MotionSource, skeleton, source.MotionClip, source.Capture, motion, work, status, token, source.Rebuild,
                races, playing == null ? null : RaceFit.Lengths(playing));
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
        var fingerprint = await framework.RunOnFrameworkThread(() => AnimationRuntime.InspectPap(pap.Bytes).GetValueOrDefault(clip.BindingIndex, string.Empty));
        return new MotionReplacement(pap.Bytes, fingerprint, AnimationPap.Hash(pap.Bytes), frames, action, armature, report, kind);
    }

    /// <summary>
    /// Builds the edited clip and hands it to <paramref name="show"/>, whose message becomes the
    /// status: the GPose preview. A changed length bakes the motion first. Nothing is saved.
    /// <paramref name="motionFrames"/> are facial motions' own lengths (see <see cref="TimelineConvert.Apply"/>).
    /// <paramref name="links"/> are the partner tracks of the document's link layers, taken on the framework thread.
    /// <paramref name="facesIntoMod"/>: copied faces and lips play from the preview's mod as a save to <paramref name="saveTo"/> would put them
    /// into its mod's pack (a new pack's name for a new mod), never refused for the pack's group being Off.
    /// <paramref name="result"/> takes this job's own failure, inside the job, before the service reads idle (a preview's note is its own
    /// job's error, not the last failed job of any kind); left as it is when no job starts (the service busy), which returns null.
    /// </summary>
    public Task? PreviewTimeline(AnimationTimelineSource source, TimelineDocument document,
        Func<AnimationTimelineBuild, CancellationToken, Task<string>> show, IReadOnlyDictionary<string, int>? motionFrames = null,
        SkeletonStandard? repair = null, MotionLinkSet? links = null, (string Race, string Face)? faces = null,
        IReadOnlyDictionary<string, byte[]>? lipSounds = null, bool facesIntoMod = false,
        AnimationDestination saveTo = AnimationDestination.NewMod, PreviewJobResult? result = null) => Launch(token => PreviewJobResult.Watch(result, async () =>
    {
        var request = TimelineRequest(source, document, AnimationDestination.NewMod, "", repair, links: links);
        // A preview is never journaled, so a length change bakes in a folder of its own.
        var work = Path.Combine(Path.GetTempPath(), "XIV Instant Edit timeline preview", request.Id.ToString("N"));
        try
        {
            // Lips made from sounds are made from the audio the preview plays (lipSounds), and play from the library with the faces.
            var lips = faces is { } lipFolder && document.Face == null
                ? await MakeLipsAsync(source.Capture, lipFolder.Race, lipFolder.Face, document, lipSounds, work, token)
                : null;
            if (lips != null)
                document = lips.Document;
            // Faces from several sets play from the automatic library, or the saved mod's pack, as a save would leave it, from the preview's own mod;
            // into the mod's pack, faces from one of your libraries too.
            ModPackTarget? intoMod = null;
            if (facesIntoMod && faces is { } packFolder && document.Face == null &&
                (lips != null || (await FacesCopyIntoModAsync(source.Capture.CollectionId, packFolder.Race, packFolder.Face, document, token)).Copies))
                intoMod = (await ModPackTargetAsync(source, saveTo, "", null, packFolder, document.FacePack, [], [], true, true, token)).Target;
            var mixed = faces is { } folder && document.Face == null && (!facesIntoMod || intoMod != null)
                ? await MixFacesAsync(source.Capture, folder.Race, folder.Face, document, work, true, token, lips, intoMod)
                : null;
            if (mixed != null)
            {
                document = mixed.Document;
                motionFrames = RenamedFrames(motionFrames, mixed.Renamed);
            }
            var built = await BuildTimelineAsync(request, source, source.Standalone ? source.Tmb : source.Pap, document, motionFrames, work, token,
                facePap: source.Face?.Pap);
            if (mixed?.Library is { } library)
                built = built with { Also = built.Also.SetItem(library.GamePath, library.Bytes) };
            foreach (var (path, bytes) in mixed?.PackFiles ?? [])
                built = built with { Also = built.Also.SetItem(path, bytes) };
            // A face opened on its own plays through the carrier expression, in the preview's mod beside it.
            if (document.Face is { } carriedFace && !source.Standalone)
                built = built with
                {
                    Also = built.Also.SetItem(FaceCarrier.GamePath, FaceCarrier.Build(
                        data.GetFile(FaceCarrier.GamePath)?.Data ?? throw new InvalidDataException("Could not read the game's expression file."),
                        source.Clip.Name, FaceCarrier.PackOf(source.Clip.GamePath), carriedFace.Frames)),
                };
            Status = "Showing the preview";
            Status = await show(built, token);
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch (IOException) { }
        }
    }));

    /// <summary>Each library file with the folder of the mod it goes into, from <paramref name="installed"/>; refused when that mod isn't installed.</summary>
    internal static IReadOnlyList<(TimelineLibraryFile File, string ModRoot)> LibraryRoots(IReadOnlyList<TimelineLibraryFile> files,
        IEnumerable<(string Directory, string Name, string Root)> installed)
    {
        var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in installed)
            if (mod.Directory.Length > 0 && mod.Root.Length > 0)
                roots.TryAdd(mod.Directory, mod.Root);
        return [.. files.Select(file => roots.TryGetValue(file.ModDirectory, out var root) ? (file, root)
            : throw new InvalidDataException($"{file.Name} isn't installed."))];
    }

    /// <summary>
    /// Saves a timeline edit like a rebake: into a new mod or in place, journaled for Undo.
    /// <paramref name="added"/> holds the files the timeline needs that no mod has yet, such as
    /// imported sounds, by game path; they are packaged next to the animation. A file
    /// <paramref name="beside"/> names as a copy of another (see <see cref="TimelineImport.Beside"/>)
    /// is mapped wherever that file is instead, when the animation's mod is what provides it; when the
    /// mod maps that file to different files in different options, each gets its own copy, made by
    /// <paramref name="rebuild"/> (see <see cref="TimelineImport.Rebuild"/>).
    /// <paramref name="motionFrames"/> are facial motions' own lengths (see <see cref="TimelineConvert.Apply"/>).
    /// The document's excluded bones lose their tracks, and with <paramref name="repair"/> the motion is
    /// retargeted onto that standard skeleton, as the old rebakes did, in the same bake.
    /// In place, <paramref name="replaced"/> are the mod's own sound files the edit writes over (see
    /// <see cref="TimelineSoundEdits.Bake"/>): they are read, checked and journaled with the animation,
    /// so Undo restores them too. <paramref name="copied"/> are the sounds copies were made from, by
    /// game path, with the hash of the bytes they were made from (see <see cref="TimelineSoundBake.Bases"/>):
    /// each must still be what the collection gives. <paramref name="aliases"/> are game paths that share an
    /// <paramref name="added"/> file (alias to that file's game path: a prop material's other version folders, see
    /// <see cref="Timeline.PropCopy.Aliases"/>); they are mapped to that one file and go with it.
    /// <paramref name="links"/> are the partner tracks of the document's link layers, taken on the framework thread; null leaves the links out.
    /// With <paramref name="allRaces"/> the save writes a copy for every file the races load, each built for the race in its path (see <see cref="RaceCopies"/>),
    /// except those of <paramref name="skipRaces"/>; a face session's goes into every other player race and face folder instead (<see cref="FaceRaceCopiesAsync"/>).
    /// An emote's no-target pair gets the saved motion too (<see cref="NoTargetPairAsync"/>).
    /// Faces from several sets (<see cref="MixedFaces"/>) are copied into the automatic library for the character's race and
    /// face folder (<paramref name="faces"/>), in the same journal; the race copies keep the faces as placed. With lips made from sounds, an
    /// All races save puts each file's faces and lips into the library for every race and face that plays it (<see cref="MixRacesAsync"/>).
    /// <paramref name="libraryFiles"/> are sounds and effects added from your libraries: they go into those mods (see <see cref="LibraryRoots"/>).
    /// <paramref name="option"/> is the option a New mod or New option save goes into, <paramref name="batch"/> the Save every actor it belongs to
    /// (see <see cref="AnimationBakeRequest.Option"/> and <see cref="AnimationBakeRequest.Batch"/>), and <paramref name="batchCollections"/> the
    /// collections its actors play through: the files this save writes are read there before its option goes on (<see cref="AnimationResources.ReadBeforeAsync"/>).
    /// <paramref name="facesIntoMod"/>: copied faces and lips go into a pack of the saved mod instead of the expression library (Expressions to,
    /// <see cref="ModPackTarget"/>), with the lips' records in its <see cref="ModLipRecords"/> file.
    /// <paramref name="ownFiles"/> are added files the saved mod holds itself, whatever another mod gives there (the library sounds and
    /// effects copied into it and the textures and sounds the effects need, <see cref="TimelineLibraryCopies.OwnFiles"/>; see <see cref="AddedFilesAsync"/>).
    /// <paramref name="modFile"/>, in place: the source is that file of a mod, read and written as it is whether or not its option is on, at every
    /// place the mod maps it (<see cref="AnimationFileChange.EveryMapping"/>); an emote's no-target pair is a file of its own then and stays as it is.
    /// </summary>
    /// <returns>The job's id, which <see cref="LastResult"/> carries once it ends; null when another job is running.</returns>
    public Guid? EditTimeline(AnimationTimelineSource source, TimelineDocument document, AnimationDestination destination,
        string modName, IReadOnlyDictionary<string, byte[]> added, IReadOnlyDictionary<string, string>? beside = null,
        IReadOnlyDictionary<string, int>? motionFrames = null, SkeletonStandard? repair = null,
        IReadOnlyDictionary<string, Func<byte[], byte[]>>? rebuild = null,
        IReadOnlyDictionary<string, TimelineSoundReplacement>? replaced = null, IReadOnlyDictionary<string, string>? copied = null,
        IReadOnlyDictionary<string, string>? cutSounds = null, IReadOnlyDictionary<string, string>? aliases = null, MotionLinkSet? links = null,
        bool allRaces = false, IReadOnlySet<ushort>? skipRaces = null, (string Race, string Face)? faces = null,
        IReadOnlyList<TimelineLibraryFile>? libraryFiles = null, AnimationOptionTarget? option = null, Guid? batch = null,
        IReadOnlyDictionary<string, byte[]>? lipSounds = null, bool facesIntoMod = false, IReadOnlySet<string>? ownFiles = null,
        IReadOnlyList<Guid>? batchCollections = null, bool silentTwin = true, PinnedModFile? modFile = null)
    {
        if (Busy) return null;
        var request = TimelineRequest(source, document, destination, modName.Trim(), repair, cutSounds, links) with { Option = option, Batch = batch, SilentTwin = silentTwin };
        var started = Launch(async token =>
        {
            RequireRecovery();
            // A save of Save every actor reads a file an earlier save of the batch wrote as the one from before (BatchSources).
            var batchSources = batch is { } batchId ? SourcesOf(batchId) : null;
            AnimationResources.Batch = batchSources;
            AnimationResources.ModFile = modFile;
            if (destination == AnimationDestination.NewMod && !ModPaths.IsSafeNewModName(request.ModName))
                throw new InvalidDataException("Choose a valid mod name before saving.");
            if (source.Document == null) throw new InvalidOperationException(source.ReadOnlyReason ?? "This timeline can't be edited.");
            if (replaced is { Count: > 0 } && destination != AnimationDestination.InPlace)
                throw new InvalidDataException("A mod's sound can only be changed when saving in place.");
            // The race copies would be built from the actor's own file, not the other race's motion the edit was made on.
            if (allRaces && source.LoadedAs is { DonorPath: not null })
                throw new InvalidOperationException(RaceLoads.NoAllRaces);
            // Sounds and effects added from a library go into it: it must still be installed.
            var libraryRoots = libraryFiles is { Count: > 0 } ? LibraryRoots(libraryFiles, await animationMods.FaceLibraryRootsAsync()) : null;
            var capture = request.Capture;
            CheckBones(request, source);
            await CheckActorAsync(capture, false);
            // The file must still be the one the editor loaded, or the edit would drop newer work.
            await resources.CheckAsync(capture.CollectionId, [source.Resource, .. source.Face is { } played ? [played.Resource] : Array.Empty<AnimationResource>()], token);
            // The file the timeline lives in: the clip's PAP, or an expression's own TMB; and the face an expression plays.
            var edited = source.Resource.GamePath;
            var faceFile = source.Face?.Resource.GamePath;
            // All races: the files the races load are written too. With lips made from sounds, each race's are made below with its faces.
            var everyRace = allRaces && !source.Standalone && document.Face == null && destination != AnimationDestination.Library;
            // A face session's All races is its own: the face goes into every other player race and face folder (FaceRaceCopiesAsync).
            var everyFace = allRaces && document.Face != null && destination != AnimationDestination.Library;
            var raceLips = everyRace && faces != null && !document.Events.IsDefault && document.Events.Any(ev => ev.LipsOf != null);
            // Lips made from sounds, from the audio the save writes (lipSounds), for the character's face alone.
            var lips = faces is { } lipFolder && document.Face == null && !raceLips
                ? await MakeLipsAsync(capture, lipFolder.Race, lipFolder.Face, document, lipSounds, journals.DirectoryFor(request.Id), token)
                : null;
            if (lips != null)
                document = lips.Document;
            // A new mod gets the loop's startup from the same mod too, or the startup's loop, unchanged.
            // Where it comes from is read now: the collection may have changed since the capture.
            var candidate = AnimationBakeRules.CompanionCandidate(capture, source.Startup, source.Resource, destination);
            var companion = candidate == null ? null
                : AnimationBakeRules.CompanionFrom(candidate, (await resources.ReadAsync(capture.CollectionId, candidate, token)).Resource, source.Resource);
            // All races: worked out again here, as the collection may have changed since the footer showed it.
            RaceCopyPlan? racePlan = null, halfPlan = null;
            RaceCopyBuilds? halfBuilds = null;
            // The mods' meta.json files the Sounds and effects checks read, once each (SilentTwinMeta.SilentTwinProblem).
            var metas = new Dictionary<string, System.Text.Json.Nodes.JsonObject?>(StringComparer.OrdinalIgnoreCase);
            // The copies start from the edit as made, with every layer: the edited file below may keep only those its race's standard holds.
            var copyRequest = request;
            var copyDocument = document;
            sbyte blendHint = 0;
            if (everyRace)
            {
                blendHint = await framework.RunOnFrameworkThread(() =>
                    AnimationRuntime.InspectPapBlendHints(source.MotionSource).GetValueOrDefault(source.MotionClip.BindingIndex));
                var chosenRepair = request.RepairModel == null ? request.RepairTarget : null;
                racePlan = RaceCopies.Without(await RaceCopyPlanAsync(source, request.ExcludedBones, document.Motion, chosenRepair, token), skipRaces);
                // The edited file is built for the race in its path too, whichever race the character is.
                if (RaceCopies.EditedRebuilds(racePlan.Files[0], chosenRepair, source.FileModel, AnimationSkeletonIndex.ModelFromPath(source.Clip.SkeletonPath)))
                {
                    request = RaceCopies.CopyRequest(request, racePlan.Files[0], EditedOn(source), blendHint);
                    if (document.MotionChanged)
                        document = document with { Motion = request.Timeline!.Motion };
                }
                // The edited file's copy request names its own race's standard: the other half takes the Skeleton choice the user made.
                (halfPlan, halfBuilds) = await OtherHalfCopiesAsync(request, source, chosenRepair, skipRaces, metas, token);
                request = request with
                {
                    Timeline = request.Timeline! with { RaceCopies = [.. RaceCopies.CopyPaths(racePlan), .. halfPlan == null ? [] : RaceCopies.CopyPaths(halfPlan)] },
                };
            }
            // Expressions to This mod: the copied faces and lips go into a pack of the saved mod (ModPackTarget) instead of the library.
            var intoModSave = facesIntoMod && faces != null && document.Face == null && destination != AnimationDestination.Library;
            // The timelines the save writes, which the mod's lip records name: the edited file and an All races save's copies.
            string[] timelines = [edited, .. request.Timeline!.RaceCopies];
            ModPackTarget? intoMod = null;
            var (recordsRead, mergeRecords) = (false, false);
            ImmutableArray<ModLipRecord> heldRecords = [];
            if (intoModSave && faces is { } packFolder)
            {
                // Faces copied only because they come from one of your libraries stay there when the mod's group is Off (ModPackTargetAsync).
                var (copiesFaces, ownOnly) = lips != null || raceLips ? (true, false)
                    : await FacesCopyIntoModAsync(capture.CollectionId, packFolder.Race, packFolder.Face, document, token);
                (intoMod, recordsRead, heldRecords, mergeRecords) = await ModPackTargetAsync(source, destination, request.ModName, option, packFolder, document.FacePack,
                    timelines, lips == null ? [] : lips.Records.Select(lip => lip.Name), copiesFaces, false, token, ownOnly);
            }
            string[] raceReads = [.. racePlan == null ? [] : RaceCopies.ManifestPaths(racePlan, destination), .. halfPlan == null ? [] : RaceCopies.ManifestPaths(halfPlan, destination)];
            var manifest = await resources.ManifestAsync(capture,
                [edited, .. faceFile == null ? Array.Empty<string>() : [faceFile], .. companion == null ? Array.Empty<string>() : [companion],
                 .. replaced?.Keys ?? [], .. raceReads], destination, token);
            if (manifest.Resources.First(r => string.Equals(r.GamePath, edited, StringComparison.OrdinalIgnoreCase)).Hash != source.Resource.Hash)
                throw new IOException("The animation file changed while saving. Open the timeline again.");
            if (faceFile != null && manifest.Resources.First(r => string.Equals(r.GamePath, faceFile, StringComparison.OrdinalIgnoreCase)).Hash != source.Face!.Resource.Hash)
                throw new IOException("The face file changed while saving. Open the timeline again.");
            // Sounds and effects Off: the collection plays a clip's twin, and saving from it would drop the clip's sounds and effects.
            if (SilentTwinMeta.SilentTwinProblem(manifest.Resources, metas) is { } off)
                throw new InvalidOperationException(off);
            // A sound copy made from bytes the collection no longer gives would drop the newer sound.
            foreach (var (path, hash) in copied ?? ImmutableDictionary<string, string>.Empty)
            {
                var (now, _) = await resources.ReadAsync(capture.CollectionId, path, token);
                TimelineSoundUsage.CheckCopied(path, hash, now.Hash);
            }
            // All races with lips made from sounds: every face of every race that plays a written file gets that file's faces and lips in
            // the library, which this save writes too. A face folder counts when it is a player face and the collection gives its resident
            // face, the game's or a mod's.
            RaceLipBuild? raceBuild = null;
            if (raceLips && faces is { } own)
            {
                static string ResidentFace(ushort race, string face) => $"chara/human/c{race:D4}/animation/{face}/resident/face.pap";
                var plan = racePlan!;
                // The player faces come from the game's sheets and EST table, read here off the game thread when nothing has read them yet.
                var residentFaces = await Task.Run(() => plan.Files.SelectMany(file => file.PlayedBy.IsDefault ? [] : file.PlayedBy).Distinct()
                    .SelectMany(race =>
                    {
                        var players = PlayerFaceFolders(race);
                        return GameFaceFolders.Where(face => LipSyncRaces.PlayerFace(players, face)).Select(face => ResidentFace(race, face));
                    }).ToList(), token);
                var fromMods = await resources.ModNamesAsync(capture.CollectionId, residentFaces);
                var given = residentFaces.Where((path, i) => fromMods[i] != null || resources.GameFileExists(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                raceBuild = await MixRacesAsync(capture, own, document,
                    LipSyncRaces.Groups(plan, (race, face) => given.Contains(ResidentFace(race, face)), GameFaceFolders),
                    lipSounds, journals.DirectoryFor(request.Id), token, intoMod);
            }
            // Faces from several sets play from the automatic library, or the saved mod's pack, which this save writes too; into the mod's pack,
            // faces from one of your libraries too.
            var mixed = raceBuild != null ? raceBuild.Own
                : faces is { } folder && document.Face == null && (!intoModSave || intoMod != null)
                ? await MixFacesAsync(capture, folder.Race, folder.Face, document, journals.DirectoryFor(request.Id), false, token, lips, intoMod)
                : null;
            if (mixed != null)
            {
                // The edited file plays its own file's faces, whichever race the character's face folder is in.
                document = raceBuild != null ? raceBuild.Documents[racePlan!.Files[0].GamePath] : mixed.Document;
                motionFrames = RenamedFrames(motionFrames, mixed.Renamed);
            }
            var built = await BuildTimelineAsync(request, source, manifest.Files[edited], document, motionFrames,
                journals.DirectoryFor(request.Id), token, placeProps: true, facePap: faceFile == null ? null : manifest.Files[faceFile]);
            // An expression's timeline nothing changed is left as it is when only its face is saved.
            var timelineChanged = !built.Bytes.AsSpan().SequenceEqual(manifest.Files[edited]);
            if (destination == AnimationDestination.InPlace && FaceChanged(document) && FaceInPlaceProblem(source, timelineChanged) is { } inPlace)
                throw new InvalidDataException(inPlace);
            // Warned of, not refused: the saved mod may be meant for characters with a bigger skeleton.
            var tooSmall = !source.Standalone && await framework.RunOnFrameworkThread(() =>
                PlayProblem(capture.ActorIndex, source.Clip.Partial, built.Bytes, built.BindingFingerprint)) == SkeletonTooSmall;
            // A face opened on its own and made to move: the expressions that play it get their timelines retimed to play it whole, beside it.
            var retimed = IsFaceCapture(capture) && !source.Standalone && document.Face is { Still: false } moving && destination != AnimationDestination.Library
                ? await RetimedExpressionsAsync(source, moving, destination, option, token) : RetimedExpressions.None;
            var withExpressions = retimed.Added.IsEmpty ? added
                : added.Concat(retimed.Added.Where(file => !added.ContainsKey(file.Key))).ToDictionary(StringComparer.Ordinal);
            var (files, reusedFrom, owners, copies, kept) = await AddedFilesAsync(capture, destination, source.Resource, withExpressions, beside, rebuild, aliases, ownFiles, token);
            var reused = reusedFrom.Select(file => file.GamePath).ToList();
            var written = built.Also.IsEmpty || timelineChanged ? ImmutableDictionary<string, byte[]>.Empty.Add(built.GamePath, built.Bytes)
                : ImmutableDictionary<string, byte[]>.Empty;
            var outputs = AnimationBakeRules.WithCompanion(written.SetItems(built.Also), manifest, source.Resource, companion);
            // The mod's own sounds the edit changes are written over like the animation, at a fresh path.
            if (replaced is { Count: > 0 })
                outputs = TimelineSoundUsage.ReplacedOutputs(outputs, manifest.Resources, source.Resource, replaced);
            // So are the mod's own expression timelines a moving face retimes, in place; the save checks them as read.
            foreach (var (resource, before, after) in retimed.Replaced)
            {
                outputs = outputs.SetItem(resource.GamePath, after);
                manifest = manifest with
                {
                    Resources = [.. manifest.Resources, resource], Files = manifest.Files.SetItem(resource.GamePath, before),
                };
            }
            var attachOverrides = built.Manipulations;
            // The option each race copy renamed in place belongs to: only its mappings take the copy.
            IReadOnlyDictionary<string, (string GamePath, string File)>? raceOwners = null;
            // A bending prop's clip is baked from each race's saved body clip: the edited file's, and each race copy's.
            var racePaps = new Dictionary<ushort, (byte[] Pap, int Binding)>();
            var bends = !source.Standalone && document.Face == null && !document.Events.IsDefault && document.Events.Any(e => e.Source?.Slot != null);
            if (bends && RaceOfPath(built.GamePath) is { } editedRace)
                racePaps[editedRace] = (built.Bytes, new AnimationPap(built.Bytes).Entries[source.EntryIndex].Binding);
            // The races whose copy couldn't keep the edited penetration, for the save's message.
            var unkeptNote = "";
            if (racePlan != null)
            {
                // Each copy plays its own file's faces and lips when the save made them for every race, else the faces as placed.
                var raceBuilds = await BuildRaceCopiesAsync(copyRequest, source, path => raceBuild?.Documents.GetValueOrDefault(path) ?? copyDocument,
                    _ => motionFrames, racePlan, manifest, manifest.Files[edited], request.RepairTarget == null ? built : null, blendHint, token);
                outputs = outputs.SetItems(raceBuilds.Outputs).SetItems(halfBuilds?.Outputs ?? ImmutableDictionary<string, byte[]>.Empty);
                raceOwners = raceBuilds.Owners.SetItems(halfBuilds?.Owners ?? ImmutableDictionary<string, (string, string)>.Empty);
                files = files.Concat(raceBuilds.Added).Concat(halfBuilds?.Added ?? ImmutableDictionary<string, byte[]>.Empty).ToDictionary(StringComparer.Ordinal);
                attachOverrides = [.. attachOverrides.Concat(raceBuilds.Manipulations).Distinct()];
                unkeptNote = RaceCopies.UnkeptNote(raceBuilds.Unkept, copyRequest.Timeline?.Motion);
                foreach (var (path, bytes) in bends ? raceBuilds.Rebuilt : ImmutableDictionary<string, byte[]>.Empty)
                    if (RaceOfPath(path) is { } race)
                        racePaps.TryAdd(race, (bytes, new AnimationPap(bytes).Entries[source.EntryIndex].Binding));
            }
            // All races for a face: the face as this save writes it, else as loaded, goes to every other player race and face folder at the same
            // path there, written and undone as race copies are (each in the request's copies, an in-place one renamed in its option only).
            FaceRaceCopies? faceRaces = null;
            if (everyFace)
            {
                var face = source.MotionTarget;
                var facePath = face.Resource.GamePath;
                var faceAsLoaded = manifest.Files[facePath];
                var faceEdited = FaceChanged(document);
                // The face as this save writes it when edited, else the session's face file as loaded.
                faceRaces = await FaceRaceCopiesAsync(source, document, destination, faceEdited ? outputs.GetValueOrDefault(facePath) ?? faceAsLoaded : faceAsLoaded,
                    face.BaseMotion ?? faceAsLoaded, faceEdited, Path.Combine(journals.DirectoryFor(request.Id), "races"), token);
                if (faceRaces.Paths.Any(path => outputs.ContainsKey(path) || files.ContainsKey(path)))
                    throw new InvalidDataException("A face copy for another race shares a file with this save.");
                // In place, a file this save would write unchanged (a face saved for every race as it is) stays as it is, unless files go
                // beside it: those are mapped where its rename puts it.
                if (destination == AnimationDestination.InPlace && files.Count == 0 && faceRaces.Added.IsEmpty)
                    outputs = outputs.RemoveRange([.. outputs.Where(o => manifest.Files.TryGetValue(o.Key, out var was) && was.AsSpan().SequenceEqual(o.Value)).Select(o => o.Key)]);
                outputs = outputs.SetItems(faceRaces.Outputs);
                raceOwners = (raceOwners ?? ImmutableDictionary<string, (string GamePath, string File)>.Empty).ToImmutableDictionary().SetItems(faceRaces.Owners);
                files = files.Concat(faceRaces.Added).ToDictionary(StringComparer.Ordinal);
                if (faceFile != null)
                    owners = owners.Concat(faceRaces.Added.Keys.Select(path => KeyValuePair.Create(path, faceFile))).ToDictionary(StringComparer.Ordinal);
                var read = faceRaces.Read.Where(file => !manifest.Resources.Any(r => r.GamePath == file.Resource.GamePath)).ToList();
                manifest = manifest with
                {
                    Resources = [.. manifest.Resources, .. read.Select(file => file.Resource)],
                    Files = manifest.Files.SetItems(read.Select(file => KeyValuePair.Create(file.Resource.GamePath, file.Bytes))),
                };
                request = request with { Timeline = request.Timeline! with { RaceCopies = [.. request.Timeline.RaceCopies, .. faceRaces.Paths] } };
                // An expression's face copies are mapped beside the face's own file, in its mod and option, changed or not: it is written too.
                if (!faceRaces.Added.IsEmpty && faceFile != null && !outputs.ContainsKey(faceFile))
                    outputs = outputs.SetItem(faceFile, faceAsLoaded);
            }
            // Added files go beside the file the save writes: an expression's face when only the face is written, else the edited file (the
            // face's copies beside the face all the same, their owner). The two may be in different mods.
            var addedFor = faceFile != null && outputs.ContainsKey(faceFile) && !outputs.ContainsKey(edited) ? faceFile : edited;
            // The emote's no-target pair (/dote alone plays sp04_no_target.pap): the saved motion goes into it too, beside the edited file in the
            // same mod and option, its own timeline kept. In place it is written over the option's own file as a race copy is, or added beside.
            // Only the edited file's pair: the race copies' stay as they are.
            var (pair, pairNote) = modFile != null ? (null, "") : await NoTargetPairAsync(source, document, built, destination,
                path => outputs.ContainsKey(path) || files.ContainsKey(path), token);
            if (pair != null)
            {
                request = request with { Timeline = request.Timeline! with { NoTargetPair = pair.GamePath } };
                if (pair.Renames)
                {
                    outputs = outputs.SetItem(pair.GamePath, pair.Bytes);
                    raceOwners = (raceOwners ?? ImmutableDictionary<string, (string GamePath, string File)>.Empty).ToImmutableDictionary()
                        .SetItem(pair.GamePath, (source.Resource.GamePath, source.Resource.RelativePath!));
                    manifest = manifest with
                    {
                        Resources = [.. manifest.Resources, pair.Current], Files = manifest.Files.SetItem(pair.GamePath, pair.CurrentBytes),
                    };
                }
                else
                    files = files.Append(KeyValuePair.Create(pair.GamePath, pair.Bytes)).ToDictionary(StringComparer.Ordinal);
            }
            // Bending props: the slot files go beside the animation, the IMC edit with the attach overrides. In place, the slots the clip
            // was opened with lose an earlier save's files (written again, or gone with the prop) and, gone, the IMC edit.
            var gear = await GearPropFilesAsync(source, document, destination, racePaps, token);
            var opened = SlotsHeld(source.Document);
            var holds = SlotsHeld(document);
            ImmutableArray<ImcManipulation> imc = [.. gear.Imc, .. opened.Where(slot => !holds.Contains(slot)).Select(slot => GearPropSlots.ImcFor(slot) with { Remove = true })];
            if (!gear.Files.IsEmpty)
            {
                if (gear.Files.Keys.Any(files.ContainsKey) || gear.Aliases.Keys.Any(kept.ContainsKey))
                    throw new InvalidDataException("A bending prop shares a file with another prop.");
                files = files.Concat(gear.Files).ToDictionary(StringComparer.Ordinal);
                kept = kept.Concat(gear.Aliases).ToDictionary(StringComparer.Ordinal);
            }
            // Only the slots of the clip as opened: the mod may map a slot in an option that is off for another of its clips.
            // A summon still without a source (its files couldn't be read back) keeps its slot's files and IMC edit as they are.
            var dropping = SlotsToDrop(source.Document, document);
            (string, IReadOnlyCollection<ushort>)? dropSlots = destination == AnimationDestination.InPlace && !dropping.IsEmpty
                ? (built.GamePath, [.. dropping.Select(slot => slot.Set)]) : null;
            // The motion the layers were baked onto goes with the journal, so the edit can be opened again.
            var motionFile = manifest.Files[source.MotionTarget.Resource.GamePath];
            var motionBase = MotionBase(source, document, motionFile, request.RepairTarget)
                             ?? await RebuiltMotionBaseAsync(request, source, document, manifest.Files[edited], token);
            // Into the mod: a pack of the mod's own is written over where the mod maps it, as the edited file is; the rest go into its group.
            List<(string GamePath, byte[] Bytes)> facePacks = [];
            if (intoMod != null)
            {
                ImmutableArray<(string GamePath, byte[] Bytes)> packFiles = raceBuild?.PackFiles ?? mixed?.PackFiles ?? [];
                var modsOwn = new Dictionary<string, (AnimationResource Resource, byte[] Bytes)>(StringComparer.Ordinal);
                if (intoMod.OwnPack)
                    foreach (var (path, _) in packFiles)
                        if (await ModPackCurrentAsync(capture, intoMod, path, token) is { Current: { } resource, Bytes: { } bytes } &&
                            !ModFacePackMeta.IsPackFile(resource.RelativePath))
                            modsOwn[path] = (resource, bytes);
                var (overOwn, group) = RoutePacks(packFiles, intoMod.OwnPack, modsOwn.ContainsKey);
                if (overOwn.Any(file => outputs.ContainsKey(file.GamePath)))
                    throw new InvalidDataException("The copied faces and the saved face share the same file.");
                outputs = outputs.SetItems(overOwn.Select(file => KeyValuePair.Create(file.GamePath, file.Bytes)));
                var read = overOwn.Where(file => !manifest.Resources.Any(r => r.GamePath == file.GamePath)).Select(file => modsOwn[file.GamePath]).ToList();
                manifest = manifest with
                {
                    Resources = [.. manifest.Resources, .. read.Select(file => file.Resource)],
                    Files = manifest.Files.SetItems(read.Select(file => KeyValuePair.Create(file.Resource.GamePath, file.Bytes))),
                };
                facePacks = group;
            }
            var timelineEdit = request.Timeline!;
            if (timelineEdit.Face is { } savedFace)
                timelineEdit = timelineEdit with { Face = savedFace with { AfterFingerprint = built.BindingFingerprint } };
            if (motionBase != null)
                timelineEdit = timelineEdit with { MotionBaseHash = AnimationPap.Hash(motionBase) };
            // An As saved prop's layers were baked onto the mod's prop clips as loaded: those go with the journal too.
            var propBases = motionBase == null ? ImmutableDictionary<ushort, PropBaseFile>.Empty : KeptPropBases(source, timelineEdit);
            if (!propBases.IsEmpty)
                timelineEdit = timelineEdit with { PropBaseHashes = propBases.ToImmutableDictionary(kept => kept.Key, kept => kept.Value.Hash) };
            // The slot files this save writes for its animated props: a save of prop layers alone leaves the clip's own file as it was,
            // so Edit again knows the saved state by these.
            if (timelineEdit.PropMotion is { } savedProps)
            {
                var slotFiles = ImmutableDictionary<ushort, string>.Empty;
                foreach (var set in savedProps.Keys)
                    if (gear.Files.TryGetValue(GearPropSlots.PapPath(set), out var slotFile))
                        slotFiles = slotFiles.SetItem(set, AnimationPap.Hash(slotFile));
                if (!slotFiles.IsEmpty)
                    timelineEdit = timelineEdit with { PropFileHashes = slotFiles };
            }
            // The bake has used the partner tracks: the journal kept in Recovery doesn't hold on to them.
            var journaled = request with { Timeline = timelineEdit with { Links = null } };
            // A face saved for every race that every folder has already, with nothing else to write.
            if (faceRaces != null && outputs.IsEmpty && files.Count == 0 && imc.IsEmpty && attachOverrides.IsEmpty)
                throw new InvalidDataException("Nothing changed.");
            var journal = await commits.PrepareAsync(journaled, manifest, outputs, token,
                files.Count > 0 ? (addedFor, files, owners, copies, kept) : null,
                attachOverrides.IsEmpty && imc.IsEmpty ? null : (built.GamePath, attachOverrides), mixed?.Library, libraryRoots, imc, dropSlots,
                raceLibraries: raceBuild?.Files, raceOwners: raceOwners, facePacks: facePacks.Count > 0 ? facePacks : null, facePacksFor: edited,
                ownFiles: ownFiles, besideOwnFile: retimed.Added.IsEmpty ? null : retimed.Added.Keys.ToHashSet(StringComparer.Ordinal), everyMapping: modFile != null);
            // The commit saves it before it writes anything.
            if (intoModSave && recordsRead && !mergeRecords && destination == AnimationDestination.InPlace && source.Resource.ModRoot is { Length: > 0 } lipRoot)
                journal.LipRecords = ModLipRecords.Edit(lipRoot, timelines, heldRecords, LipRecordsFor(timelines, mixed?.LipRecords ?? []));
            if (motionBase != null)
                KeepMotionBase(journal.Id, motionBase);
            foreach (var (set, file) in propBases)
                KeepMotionBase(journal.Id, file.Pap, PropBaseName(set));
            // Faces played from the library or the mod's pack as an earlier save left it: undoing that save waits for this one.
            if (mixed is { Library: null, PlaysFrom: { } playsFrom })
                reused.Add(playsFrom);
            if (raceBuild != null)
                reused.AddRange(raceBuild.PlaysFrom);
            // Added to the packs the staging found unchanged, which it noted already.
            var newlyReused = reused.Where(path => !journal.ReusedFiles.Contains(path, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (newlyReused.Count > 0)
            {
                journal.ReusedFiles.AddRange(newlyReused);
                // Each added file found in place by the mod that gives it: only an earlier edit of that mod waits for this one.
                foreach (var (path, mod) in reusedFrom)
                    if (newlyReused.Contains(path, StringComparer.OrdinalIgnoreCase))
                        journal.ReusedFrom.TryAdd(path, mod);
                journals.Save(journal);
            }
            AddRecovery(journal);
            // Save every actor: another actor's collection may inherit the one this option goes on in, and then play these files. They are
            // read there first, as that collection's files from before; its picks inherited from here leave out the batch's other options.
            if (batchSources != null && AnimationBakeRules.IsCopy(destination) && batchCollections is { Count: > 0 })
                await resources.ReadBeforeAsync(batchCollections,
                    [.. journal.Files.Where(file => !file.FacePack).Select(file => file.GamePath).Distinct(StringComparer.OrdinalIgnoreCase)], token);
            if (batchSources != null && option != null)
                journal.BatchOthers = batchSources.Elsewhere(capture.CollectionId, journal.ModDirectory, option.Group);
            await commits.CommitAsync(journal, manifest, async () =>
            {
                await CheckActorAsync(capture, false);
                if (AnimationBakeRules.NewMotion(document, request.RepairTarget)) await resources.CheckSkeletonsAsync(capture, [source.Clip], token);
                await framework.RunOnFrameworkThread(() => CheckIdentityOnFramework(capture, false));
            }, message =>
            {
                Status = message;
                if (message.StartsWith("Committing", StringComparison.Ordinal)) CanCancel = false;
            }, token);
            if (destination == AnimationDestination.InPlace)
            {
                var updated = capture.Sources.Concat(capture.ExpressionTimeline is { } expression ? [expression] : []).Select(s =>
                    journal.Files.FirstOrDefault(f => f.AddedFor == null && !f.Twin && f.GamePath == s.GamePath) is { } file
                        ? s with
                        {
                            Hash = file.AfterHash, ResolvedPath = file.Target,
                            ModDirectory = file.ModDirectory, ModRoot = file.ModRoot, RelativePath = file.RelativePath,
                        }
                        : s).ToImmutableArray();
                await framework.RunOnFrameworkThread(() => Observer.UpdateSources(capture.Id, updated));
            }
            var notesNote = "";
            try
            {
                // Every library file the save wrote: the library's own, and an All races save's file for each other race and face.
                if (mixed?.Library is { } library)
                    await FaceLibraries.UpdateAsync(library.ModDirectory, library.Marker.Name, library.ModRoot, LibraryPaths(journal));
                // The library notes which sound made each lip clip, so the timeline links them again when opened; the saved mod does in its
                // lip records, for every timeline the save wrote.
                if (intoModSave)
                {
                    if (recordsRead)
                        await WriteModLipRecordsAsync(AnimationBakeRules.IsCopy(destination) ? journal.ModRoot : source.Resource.ModRoot, mergeRecords, timelines,
                            heldRecords, mixed?.LipRecords ?? []);
                }
                else if (mixed != null)
                    await WriteLipRecordsAsync(mixed.LibraryRoot, mixed.LipRecords);
            }
            catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
            {
                // The save is live by now, so failing it here would call a finished save failed.
                log.Warning(e, "The timeline was saved, but its expression list or lip sync notes weren't.");
                notesNote = " Its lip sync notes couldn't be saved.";
            }
            // A face pack is no clip's source: a later save of the batch reads the pack as it is now.
            if (AnimationBakeRules.IsCopy(destination))
                batchSources?.Wrote(journal.Files.Where(file => !file.FacePack));
            if (option != null)
                batchSources?.TurnedOn(capture.CollectionId, journal.ModDirectory, option.Group, option.Option);
            journal.State = "Completed";
            var savedLine = tooSmall ? SavedSkeletonTooSmall
                : racePlan != null ? SavedForEveryRace + unkeptNote
                : FaceChanged(document) ? source.Face != null && timelineChanged ? "Expression saved." : "Face saved."
                : document.Face == null && AnimationBakeRules.NewMotion(document, request.RepairTarget) ? "Animation saved." : "Timeline saved.";
            // A face for every race says so only when another face folder got it, then whether some races play none.
            if (faceRaces != null && !tooSmall)
                savedLine = ExpressionUse.RacesMessage(savedLine, SavedForEveryRace, faceRaces.Others, faceRaces.Problem);
            journal.Message = savedLine
                + (mixed == null ? "" : MixedMessage(mixed)) + (raceBuild?.Note ?? "") + (built.Note == null ? "" : " " + built.Note) + retimed.Note + pairNote + notesNote;
            journals.Save(journal); Status = journal.Message;
        }, request.Id, source.Clip);
        // Another job may have begun since Busy was read; this one never runs then.
        return started != null ? request.Id : null;
    }

    /// <summary>
    /// The request saving <paramref name="document"/> makes. <paramref name="cutSounds"/> are the copies its
    /// sounds were cut into with the motion and what each was cut from, which Edit again plays again.
    /// The source's <see cref="AnimationTimelineSource.Rebuild"/>, when set, is the repair instead of <paramref name="repair"/>.
    /// A face session's request carries what its face is baked with (<see cref="TimelineFace.BakeDocument"/>): its layers in
    /// the face's own frames and the face's length, never the canvas's. <paramref name="links"/> are the partner tracks the
    /// bake applies the link layers with; a face's links are never on, so its request has none.
    /// </summary>
    internal static AnimationBakeRequest TimelineRequest(AnimationTimelineSource source, TimelineDocument document,
        AnimationDestination destination, string modName, SkeletonStandard? repair = null, IReadOnlyDictionary<string, string>? cutSounds = null,
        MotionLinkSet? links = null)
        => PropMotions.RequireWhole(document).Face is { } face && source.MotionTarget is { Standalone: false } target
            ? FaceRequest(source, target, document, face, destination, modName)
            : new(Guid.NewGuid(), source.Capture, destination, modName, false, AnimationOperation.EditTimeline,
            ExcludedBones: source.Standalone ? [] : document.ExcludedBones,
            RepairTarget: source.Standalone ? null : source.Rebuild?.Target.Standard ?? repair,
            Timeline: new AnimationTimelineEdit(source.Startup, source.EntryIndex, RetimeSeconds(document),
                document.MotionChanged ? document.Motion : [], Cuts: SavedCuts(document),
                CutSounds: cutSounds is { Count: > 0 } ? cutSounds.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase) : null)
            {
                Links = source.Standalone ? null : links,
                LinkPrints = source.Standalone || MotionLinks.Prints(document.Motion, links) is not { Count: > 0 } prints ? null : prints,
                PropMotion = source.Standalone || !document.PropsLayered ? null : document.PropMotion,
                StrokeHits = source.Standalone || !document.MotionChanged ? null : StrokeHitFrames(document),
                AsRace = source.Standalone ? null : source.LoadedAs?.Race,
            },
            RepairModel: source.Standalone ? null : source.Rebuild?.Model);

    /// <summary>The frames of the sounds each penetration layer placed on its strokes, by layer key, for Edit again; null without any.</summary>
    internal static ImmutableDictionary<string, ImmutableArray<int>>? StrokeHitFrames(TimelineDocument document)
    {
        var hits = (document.Events.IsDefault ? [] : document.Events).Where(ev => ev.HitsOf != null).GroupBy(ev => ev.HitsOf!, StringComparer.Ordinal).ToList();
        return hits.Count == 0 ? null
            : hits.ToImmutableDictionary(group => group.Key, group => group.Select(ev => ev.Start).Order().ToImmutableArray(), StringComparer.Ordinal);
    }

    /// <summary>
    /// The cut list a save records: the document's when it cuts, and for a stretch a whole one of the
    /// motion it stretched, so Edit again knows that motion's length.
    /// </summary>
    internal static MotionCuts? SavedCuts(TimelineDocument document) =>
        document.Cut ? document.Cuts : document.Stretched ? MotionCuts.WholeOf(document.MotionLength) : null;

    /// <summary>
    /// Refuses bones left out or a repair the clip can't take: as the old rebakes refused them, before
    /// anything is read.
    /// </summary>
    private static void CheckBones(AnimationBakeRequest request, AnimationTimelineSource source)
    {
        if (request.ExcludedBones.IsEmpty && request.RepairTarget == null)
            return;
        if (source.MotionTarget.Standalone)
            throw new InvalidOperationException("An expression's face must keep all its bones.");
        var clip = source.MotionTarget.Clip;
        if (AnimationBones.Problem(clip, request.ExcludedBones) is { } exclusion)
            throw new InvalidDataException(exclusion);
        if (request.RepairTarget is { } target && AnimationBones.Standard(clip, target, request.RepairModel) == null)
            throw new InvalidOperationException($"No {AnimationBones.StandardName(target)} skeleton was found for " +
                (request.RepairModel is { } model ? $"{AnimationBones.RaceName(model)}." : "this animation."));
    }

    /// <summary>
    /// How long the motion becomes, in seconds; null when it stays as it is. Cuts always carry it, even
    /// when the length stays (a seam blend alone). The document's length is the motion's own (see
    /// <see cref="TimelineConvert.Read"/>), not a mod's copied header length.
    /// </summary>
    internal static float? RetimeSeconds(TimelineDocument document) =>
        document.Stretched || document.Cut ? document.Length / (float)TimelineDocument.Fps : null;

    /// <summary>Whether saving <paramref name="document"/> bakes the motion: a new length, bone layers that change it, or bones left out.</summary>
    internal static bool ChangesMotion(TimelineDocument document) => AnimationBakeRules.ChangesMotion(document);

    /// <summary>The file beside a journal that holds the motion its edit's bone layers were baked onto.</summary>
    internal const string MotionBaseName = "motion-base.pap";

    /// <summary>
    /// The file whose motion saving <paramref name="document"/> bakes its edits onto (layers, cuts, a new
    /// length): the base the window keeps, else <paramref name="file"/>, the clip's file as it is. Null when
    /// the save bakes none of them, or leaves out bones or repairs too, which bakes them in for good.
    /// A bending prop's layers count as the clip's do, so an edit that holds only those can be opened again too.
    /// </summary>
    internal static byte[]? MotionBase(AnimationTimelineSource source, TimelineDocument document, byte[] file, SkeletonStandard? repair = null) =>
        document.Face is { } face
            ? source.MotionTarget.Standalone || !(document.MotionChanged || face.LengthChanged) || AnimationBakeRules.BakesLayersIn(document, repair)
                ? null : source.MotionTarget.BaseMotion ?? file
            : source.Standalone || !(document.MotionChanged || document.Cut || document.Stretched || document.PropsLayered) ||
              AnimationBakeRules.BakesLayersIn(document, repair)
                ? null : source.BaseMotion ?? file;

    /// <summary>The file beside a journal that holds the motion of the prop on slot set <paramref name="set"/> from before its edit.</summary>
    internal static string PropBaseName(ushort set) => $"prop-base-w{set:D4}.pap";

    /// <summary>
    /// The saved prop motion <paramref name="edit"/> keeps beside its journal, by slot set: for each prop it baked from As saved, the
    /// slot's weapon.pap as <paramref name="source"/> loaded it. None for an edit without prop motion.
    /// </summary>
    internal static ImmutableDictionary<ushort, PropBaseFile> KeptPropBases(AnimationTimelineSource source, AnimationTimelineEdit edit)
    {
        var kept = ImmutableDictionary<ushort, PropBaseFile>.Empty;
        foreach (var (set, entry) in edit.PropMotion ?? ImmutableDictionary<ushort, PropMotion>.Empty)
            if (entry.Base == PropBase.AsSaved && source.PropBases.TryGetValue(set, out var file))
                kept = kept.SetItem(set, file);
        return kept;
    }

    /// <summary>
    /// For a save that rebuilds the clip for another race (<see cref="AnimationBakeRules.RebuildKeepsEdits"/>): the motion
    /// from before its edits, rebuilt for that race without its cuts, length or layers. The saved file is on that race's
    /// skeleton, so Edit again brings the edits back on this. Null for every other save.
    /// </summary>
    private async Task<byte[]?> RebuiltMotionBaseAsync(AnimationBakeRequest request, AnimationTimelineSource source, TimelineDocument document,
        byte[] file, CancellationToken token)
    {
        if (!AnimationBakeRules.RebuildKeepsEdits(request, document) ||
            source.Clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
            return null;
        var skeleton = (await resources.ReadSkeletonAsync(request.Capture.CollectionId, selected.Source, token)).Bytes;
        var plain = request with { Timeline = request.Timeline! with { DurationSeconds = null, Motion = [], Cuts = null, CutSounds = null, Links = null } };
        var work = Path.Combine(journals.DirectoryFor(request.Id), "rebuilt-base");
        Directory.CreateDirectory(work);
        return (await baker.BakeAsync(source.BaseMotion ?? file, skeleton, source.MotionClip, plain,
            work, message => Status = message, token, () => CheckIdentityOnFramework(request.Capture, true), await RaceRestsAsync(request.Capture, token))).Bytes;
    }

    /// <summary>Keeps the motion beside the journal. Without it the edit still saves; it just can't be opened again.</summary>
    private void KeepMotionBase(Guid id, byte[] motion, string name = MotionBaseName)
    {
        try { AnimationJournalStore.WriteAtomic(Path.Combine(journals.DirectoryFor(id), name), motion); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Warning(e, "Could not keep the motion from before a timeline edit, so it can't be edited again.");
        }
    }

    /// <summary>
    /// Why <paramref name="journal"/>'s edit can't be opened again with its bone layers, cuts and length;
    /// null when it can: a finished timeline edit that made some of them and kept the motion from before it.
    /// </summary>
    internal static string? EditAgainProblem(AnimationEditJournal journal) => journal switch
    {
        { Request: not { Operation: AnimationOperation.EditTimeline, Timeline: not null } } or
            { Request.Timeline: { Motion.IsEmpty: true, Cuts: null, PropMotion: null } } =>
            "Only edits with bone layers, cuts or a new length can be reopened.",
        { State: "Undone" } => "This edit was undone.",
        { State: "FilesUndone" } => "This edit was not saved.",
        { State: not "Completed" } => "This edit did not finish.",
        // A rebuild for another race keeps the motion from before rebuilt for it (RebuiltMotionBaseAsync); a repair doesn't.
        { Request.ExcludedBones.IsEmpty: false } or { Request.RepairTarget: not null, Request.RepairModel: null } =>
            "This edit left out bones or repaired the skeleton, so it can't be reopened.",
        { Request.Timeline.MotionBaseHash: null } => "This edit doesn't have a copy of the original motion.",
        _ => null,
    };

    /// <summary>
    /// The capture to open <paramref name="journal"/>'s clip again with on the actor at <paramref name="actorIndex"/>: the newest
    /// the listener saw of the same clip in the same collection on that actor; else the one the edit was made from, pointed at it.
    /// </summary>
    internal static AnimationCapture EditAgainCapture(AnimationEditJournal journal, IEnumerable<AnimationCapture> history, ushort actorIndex)
        => LatestCapture(journal.Request.Capture, journal.Request.Timeline?.Startup == true, history, actorIndex);

    /// <summary>
    /// The capture to open <paramref name="saved"/>'s clip (its startup with <paramref name="startup"/>) again with on the actor at
    /// <paramref name="actorIndex"/>: the newest the listener saw of the same clip in the same collection on that actor, the same
    /// character's first; else <paramref name="saved"/> pointed at that actor, never another actor's capture. Kept edits come back
    /// on it, so a save after a game restart checks the character as it is now.
    /// </summary>
    internal static AnimationCapture LatestCapture(AnimationCapture saved, bool startup, IEnumerable<AnimationCapture> history, ushort actorIndex)
    {
        if ((startup ? saved.Startup : saved.Clip) is not { } clip)
            return saved with { ActorIndex = actorIndex };
        var same = history.Where(capture => capture.ActorIndex == actorIndex && capture.CollectionId == saved.CollectionId &&
            (startup || capture.ExpressionTimeline == null) &&
            (startup ? capture.Startup : capture.Clip) is { } other && other.GamePath == clip.GamePath && other.Name == clip.Name &&
            other.BindingIndex == clip.BindingIndex).ToArray();
        return same.FirstOrDefault(capture => capture.ActorId == saved.ActorId) ?? same.FirstOrDefault() ?? saved with { ActorIndex = actorIndex };
    }

    /// <summary>
    /// Why <paramref name="loaded"/>, the clip as it is now, can't take <paramref name="journal"/>'s layers
    /// back: its file must still be the one that edit saved. Null when it can.
    /// </summary>
    internal static string? EditAgainFileProblem(AnimationEditJournal journal, AnimationTimelineSource loaded) =>
        journal.Request.Timeline is { Face: { } face }
            // A file many faces share changes with each of their saves: the face is found by its own binding.
            ? loaded.MotionTarget is { Standalone: false } target && target.Resource.GamePath == face.GamePath && target.EntryIndex == face.EntryIndex &&
              face.AfterFingerprint.Length > 0 && target.FileFingerprint == face.AfterFingerprint
                ? null : "The face was changed after this edit."
        : journal.Request.Timeline is not { } edit || loaded.Standalone || loaded.EntryIndex != edit.EntryIndex ||
        // A copy an All races save wrote is another race's, and a no-target pair it wrote another clip: the kept motion and layers are the edited file's.
        edit.RaceCopies.Contains(loaded.Resource.GamePath, StringComparer.OrdinalIgnoreCase) ||
        string.Equals(edit.NoTargetPair, loaded.Resource.GamePath, StringComparison.OrdinalIgnoreCase) ||
        !journal.Files.Any(f => HoldsLayers(edit, f) && (f.GamePath == loaded.Resource.GamePath || f.EveryMapping) && f.AfterHash == loaded.Resource.Hash) ||
        // An edit of prop layers alone left the clip's file as it was: the prop files it wrote must still be the mod's too.
        edit.PropFileHashes is { } slotFiles && slotFiles.Any(slot => loaded.PropFileHashes.GetValueOrDefault(slot.Key) != slot.Value)
            ? "The animation was changed after this edit."
            : null;

    /// <summary>
    /// Whether <paramref name="file"/>, one <paramref name="edit"/>'s save wrote, is one whose layers and kept motion the record holds: not a file added
    /// beside the clip or its twin, nor a copy for another race or a no-target pair's other half, which are other clips.
    /// </summary>
    internal static bool HoldsLayers(AnimationTimelineEdit edit, AnimationFileChange file) => file.AddedFor == null && !file.Twin &&
        !edit.RaceCopies.Contains(file.GamePath, StringComparer.OrdinalIgnoreCase) && !string.Equals(edit.NoTargetPair, file.GamePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="loaded"/> with <paramref name="edit"/>'s layers and cuts back, on the motion from before
    /// it. The saved timeline's events are already in the edit's output frames, and its length is the
    /// output's, so a stretch comes back as one. Sounds the edit cut with the motion play their whole
    /// files again, chosen to be cut, so saving again cuts them once. Cuts that don't fit their motion
    /// throw <see cref="InvalidDataException"/>: the edit is unreadable.
    /// The props' own motion comes back with it: an edit that held some puts its entries back, each As saved one on its motion
    /// from before the edit (<paramref name="propBases"/>, as kept) and never on the file that edit wrote, which has the layers
    /// baked in; an edit without any leaves the props as the file was read.
    /// </summary>
    internal static AnimationTimelineSource WithSavedEdit(AnimationTimelineSource loaded, AnimationTimelineEdit edit, byte[] motion,
        string fingerprint, ImmutableDictionary<ushort, PropBaseFile>? propBases = null)
    {
        edit.Cuts?.Validate();
        if (loaded.Document is not { } document)
            return loaded;
        if (edit.Face is { } face)
            return WithSavedFace(loaded, document, edit, face, motion, fingerprint);
        var bases = loaded.PropBases;
        foreach (var set in edit.PropMotion?.Keys ?? [])
            bases = propBases != null && propBases.TryGetValue(set, out var kept) ? bases.SetItem(set, kept) : bases.Remove(set);
        return loaded with
        {
            Document = PropMotions.Prune(TimelineSoundEdits.Uncut(
                document with { Motion = edit.Motion, Cuts = edit.Cuts, PropMotion = edit.PropMotion ?? document.PropMotion }, edit.CutSounds)),
            BaseMotion = motion,
            BaseFingerprint = fingerprint,
            BaseHash = edit.MotionBaseHash,
            PropBases = bases,
        };
    }

    /// <summary>
    /// Writes the edited timeline into the clip's file. A changed length resamples the motion and
    /// bone layers change it, both in a bake that needs the skeleton the clip was made for.
    /// Everything else in the file must come out exactly as it went in. Placed props pick the attach state their
    /// place targets; with <paramref name="placeProps"/> (a save) the build also carries their attach overrides, one
    /// per race that plays the file (see <see cref="PropRaces"/>).
    /// </summary>
    private async Task<AnimationTimelineBuild> BuildTimelineAsync(AnimationBakeRequest request, AnimationTimelineSource source,
        byte[] pap, TimelineDocument document, IReadOnlyDictionary<string, int>? motionFrames, string workDirectory, CancellationToken token,
        bool placeProps = false, byte[]? facePap = null, Action<string>? status = null)
    {
        if (source.Document == null) throw new InvalidOperationException(source.ReadOnlyReason ?? "This timeline can't be edited.");
        var clip = source.Clip;
        // A face opened on its own is its own clip: only the face is written.
        if (document.Face != null && !source.Standalone)
            return await BuildFaceAsync(request, source, pap, document, workDirectory, token);
        // A save only (placeProps): a preview plays the other race's motion as the game would convert it.
        if (placeProps && RaceLoads.SaveProblem(source, request.RepairModel) is { } unrebuilt)
            throw new InvalidOperationException(unrebuilt);
        var manipulations = placeProps ? AttachOverrides(source, document, request.RepairModel) : [];
        document = TimelinePropPlaces.ApplyStates(document, source.Document);
        // A bending prop plays the clip of the race this file is for, the one its weapon.pap gets: none for a race without a row.
        if (RaceOfPath(source.Resource.GamePath) is { } fileRace)
            document = GearPropRows.Retarget(document, fileRace);
        // A bending prop lasts the whole clip, or the game drops it after a loop's first pass.
        // A face session writes the header as loaded (ExpressionTimeline).
        document = GearPropRows.Whole(document, clip.IsLoop, headerAsLoaded: source.Standalone && document.Face != null && source.Face != null);
        // An expression's face session: its kept face loops at the face's edited length, its header stays as loaded.
        var clipMotion = source.Standalone || !clip.IsLoop ? null : clip.Name;
        var timeline = source.Standalone && document.Face != null && source.Face is { } played
            ? ExpressionTimeline(source.Tmb, document, motionFrames, played.Clip.Name)
            : TimelineConvert.Apply(source.Tmb, document, motionFrames, clipMotion: clipMotion);
        if (source.Standalone && document.Face != null && source.Face is { } faceSource)
        {
            // An expression's timeline and the face it plays: the face's file goes beside it when the face changed.
            if (!pap.AsSpan().SequenceEqual(source.Tmb)) throw new IOException("The timeline file changed while saving. Open the timeline again.");
            _ = TmbFile.Parse(timeline);
            var expression = new AnimationTimelineBuild(source.Resource.GamePath, timeline, clip.BindingFingerprint) { Manipulations = manipulations };
            if (!FaceChanged(document))
                return expression;
            var faceBuild = await BuildFaceAsync(request, faceSource, facePap ?? faceSource.Pap, document, workDirectory, token);
            return expression with
            {
                BindingFingerprint = faceBuild.BindingFingerprint,
                Also = ImmutableDictionary<string, byte[]>.Empty.Add(faceBuild.GamePath, faceBuild.Bytes),
            };
        }
        if (source.Standalone)
        {
            // An expression's timeline is the whole file; the face it plays stays as it is.
            if (document.LengthChanged) throw new InvalidOperationException("An expression's timeline has a fixed length.");
            if (document.MotionChanged) throw new InvalidOperationException("An expression's face doesn't support bone layers yet.");
            if (!pap.AsSpan().SequenceEqual(source.Tmb)) throw new IOException("The timeline file changed while saving. Open the timeline again.");
            _ = TmbFile.Parse(timeline);
            return new AnimationTimelineBuild(source.Resource.GamePath, timeline, clip.BindingFingerprint)
            {
                Manipulations = manipulations,
                Written = new TimelineEffectPlaces.Written(source.Resource.GamePath, source.Tmb, document, motionFrames, clipMotion, null),
            };
        }
        // With a base (the file before the window saved layers into it) the motion comes from the base:
        // a bake applies the layers to it again, and with nothing to bake its own motion comes back. It names the file's race,
        // which a save that set the header to the motion's race changed since.
        var baseMotion = AnimationBakeRules.BaseWithHeader(source.BaseMotion, pap, KeepsBaseHeader(source, document));
        var motion = baseMotion ?? pap;
        var baked = AnimationBakeRules.ChangesMotion(document, request.RepairTarget);
        // A save (placeProps) of a character's motion that still tracks n_root bakes it, so the track goes, and so does a body motion that
        // tracks the jaw or ears out of bone order, so the tracks are sorted: other races play the file converted and, otherwise, lose the
        // hips' height and turn or another bone's motion. A motion from Blender is never baked again. Only for that, a bake that fails
        // writes the motion as it is, as before.
        var forced = !baked && placeProps && document.Replacement == null && await RebakeNeededAsync(clip, motion, source.EntryIndex);
        // So does one whose body is turned round on the hips: the bake moves the turn onto n_hara (BodyTurn), or the game's blend into
        // the clip twists the hips and chest against each other.
        forced = forced || !baked && placeProps && document.Replacement == null && await TurnsBodyAsync(request, source, motion, workDirectory, token);
        ushort? model = source.BaseMotion != null && document.Replacement != null ? new AnimationPap(source.BaseMotion).ModelId : null;
        if (baked || forced)
        {
            try
            {
                native.EnsureAvailable();
                if (clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
                    throw new InvalidOperationException(clip.Resolution?.Reason ?? (document.LengthChanged
                        ? "Choose the skeleton this animation was made for before changing its length."
                        : "Choose the skeleton this animation was made for before changing its motion."));
                // Layers on bones the standard lacks would be lost without a word.
                if (document.MotionChanged && request.RepairTarget is { } target && AnimationBones.Standard(clip, target, request.RepairModel) is { } standard)
                    MotionEvaluator.CheckBones(document.Motion, standard.Skeleton);
                await resources.CheckSkeletonsAsync(request.Capture, [clip], token);
                var skeleton = (await resources.ReadSkeletonAsync(request.Capture.CollectionId, selected.Source, token)).Bytes;
                Directory.CreateDirectory(workDirectory);
                var races = await RaceRestsAsync(request.Capture, token);
                var bake = await baker.BakeAsync(baseMotion ?? pap, skeleton, source.MotionClip, request,
                    workDirectory, status ?? (message => Status = message), token, () => CheckIdentityOnFramework(request.Capture, true), races);
                var bakedModel = AnimationBakeRules.CheckedModel(bake, request, source.MotionClip, baseMotion ?? pap);
                (motion, model, baked) = (bake.Bytes, bakedModel, true);
            }
            catch (Exception e) when (forced && e is InvalidDataException or InvalidOperationException or IOException or ArgumentException)
            {
                log.Warning(e, "Could not bake the n_root track, the track order or the body's turn in {GamePath}, so its motion is written as it is.", source.Resource.GamePath);
            }
        }
        // Unbaked, a file read as the race its motion is built for gets that race in its header too: only the header changes.
        if (!baked && document.Replacement == null &&
                 AnimationBakeRules.ReadAsModel(source.RaceNote == null ? null : source.FileModel, request, source.MotionClip, new AnimationPap(motion)) is { } readAs)
        {
            motion = new AnimationPap(motion).WithModel(readAs, 0);
            model = readAs;
        }
        var result = new AnimationPap(motion).WithTimeline(source.EntryIndex, timeline);
        // A replacement motion may have been written for another race (an instant startup's), and then names it in its header.
        CheckTimelineOutput(OutputCheckedAgainst(source, pap), result, source.EntryIndex, timeline, !baked && source.BaseMotion == null, model);
        // Unbaked, the motion is the file's own: what the game plays once it loads the file.
        var fingerprint = baked || source.BaseMotion != null
            ? await framework.RunOnFrameworkThread(() => AnimationRuntime.InspectPap(result).GetValueOrDefault(clip.BindingIndex, ""))
            : source.MotionClip.BindingFingerprint;
        return new AnimationTimelineBuild(source.Resource.GamePath, result, fingerprint)
        {
            Manipulations = manipulations, Note = AnimationBakeRules.HeaderChangeNote(result, pap, request),
            Written = new TimelineEffectPlaces.Written(source.Resource.GamePath, source.Tmb, document, motionFrames, clipMotion, source.EntryIndex),
        };
    }

    /// <summary>
    /// Whether <paramref name="motion"/>'s clip at entry <paramref name="entry"/> needs a bake on the skeleton <paramref name="clip"/> matched:
    /// an n_root track, or a body clip's jaw and ear tracks out of bone order (<see cref="AnimationBones.RebakeNeeded"/>). False without a
    /// match or Havok, or for a binding the bake couldn't read either: the save then writes the motion as it is, as before.
    /// </summary>
    private async Task<bool> RebakeNeededAsync(AnimationClip clip, byte[] motion, int entry)
    {
        if (native.UnavailableReason != null || clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
            return false;
        try
        {
            var binding = new AnimationPap(motion).Entries[entry].Binding;
            return await framework.RunOnFrameworkThread(() =>
            {
                return AnimationBones.RebakeNeeded(clip.GamePath, clip.SkeletonPath, selected.Skeleton, AnimationSkeleton.InspectChannels(motion, binding).Bones);
            });
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or ArgumentException or IndexOutOfRangeException)
        {
            log.Debug(e, "Could not tell whether {GamePath} tracks n_root, or the jaw or ears out of order.", clip.GamePath);
            return false;
        }
    }

    /// <summary>
    /// Whether <paramref name="motion"/>, the clip <paramref name="source"/> saves unbaked, has a whole-body turn on the hips a bake would
    /// move onto n_hara (<see cref="AnimationBakeService.TurnsBodyAsync"/>). False without a match or Havok, or when it can't be read: the
    /// save then writes the motion as it is, as before.
    /// </summary>
    private async Task<bool> TurnsBodyAsync(AnimationBakeRequest request, AnimationTimelineSource source, byte[] motion, string workDirectory, CancellationToken token)
    {
        if (native.UnavailableReason != null || source.Clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
            return false;
        try
        {
            var skeleton = (await resources.ReadSkeletonAsync(request.Capture.CollectionId, selected.Source, token)).Bytes;
            Directory.CreateDirectory(workDirectory);
            return await baker.TurnsBodyAsync(motion, skeleton, source.MotionClip, request.Capture, workDirectory, token);
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException or ArgumentException)
        {
            log.Debug(e, "Could not tell whether {GamePath} turns the body on the hips.", source.Resource.GamePath);
            return false;
        }
    }

    // The playable races' body bone rest lengths, read once a session (see RaceRestsAsync).
    private ImmutableDictionary<ushort, ImmutableDictionary<string, float>>? raceRests;

    /// <summary>
    /// What a bake measures its motion's body against (see <see cref="RaceFit"/>): the body bone rest lengths of every playable
    /// race's vanilla skeleton, read once a session, and the race of <paramref name="capture"/>'s character. Null when they
    /// can't be read: the bake then goes on as before, unmeasured.
    /// </summary>
    private async Task<RaceRests?> RaceRestsAsync(AnimationCapture capture, CancellationToken token)
    {
        var races = raceRests;
        if (races == null)
        {
            var read = ImmutableDictionary.CreateBuilder<ushort, ImmutableDictionary<string, float>>();
            try
            {
                foreach (var race in Studio.Models.RaceInfo.PlayableCodes)
                    if ((await skeletons.StandardsForAsync(capture.CollectionId, race, token)).FirstOrDefault(s => s.Standard == SkeletonStandard.Vanilla) is { } game)
                        read[race] = RaceFit.Rests(game.Skeleton);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                log.Warning(e, "Could not read the races' skeletons, so the save doesn't measure the body.");
                return null;
            }
            // A race whose skeleton couldn't be read is no candidate, and a header naming it says nothing.
            raceRests = races = read.ToImmutable();
        }
        return new RaceRests(races, RaceFit.Code(AnimationSkeletonIndex.ModelFromPath(AnimationCatalog.BaseSkeleton(capture.LoadedResourcePaths))));
    }

    /// <summary>
    /// The races (gender-race codes, 101 for c0101) a prop placed in the file at <paramref name="gamePath"/> is placed
    /// for: those the PAP load table sends to it, else the path's own, and the race a rebuild makes it for
    /// (<paramref name="rebuildModel"/>, such as "c0801").
    /// </summary>
    /// <exception cref="InvalidDataException">The file names no race, as an expression's own timeline doesn't.</exception>
    internal static IReadOnlyList<ushort> PropRaces(string gamePath, PapLoadTable? table, string? rebuildModel)
    {
        var races = new List<ushort>(table?.PlayedBy(gamePath, Studio.Models.RaceInfo.PlayableCodes) ?? []);
        if (races.Count == 0 && gamePath.Split('/') is ["chara", "human", ['c', .. var code], ..] && ushort.TryParse(code, out var own))
            races.Add(own);
        if (rebuildModel is ['c', .. var model] && ushort.TryParse(model, out var rebuilt) && !races.Contains(rebuilt))
            races.Add(rebuilt);
        return races.Count > 0 ? races : throw new InvalidDataException("Props can only be placed in a character's animation.");
    }

    /// <summary>
    /// The attach overrides a save of <paramref name="document"/> writes for <paramref name="source"/>'s placed props, for the races that play
    /// its file and the one a rebuild makes it for (<paramref name="rebuildModel"/>, see <see cref="PropRaces"/>). Only places changed since the
    /// file was loaded are written: the others are the mod's overrides already.
    /// </summary>
    private ImmutableArray<AtchManipulation> AttachOverrides(AnimationTimelineSource source, TimelineDocument document, string? rebuildModel) =>
        source.Document is { } loaded && document.Events.Concat(loaded.Events).Any(e => e.Place != null)
            ? TimelinePropPlaces.Manipulations(document, PropRaces(source.Resource.GamePath, catalog.PapTable, rebuildModel), AtchTableOf, PropTypes,
                loaded: loaded, modOverrides: source.ModAttachOverrides)
            : [];

    /// <summary>
    /// Whether saving <paramref name="document"/> of <paramref name="source"/> adds attach overrides of its own (<see cref="AttachOverrides"/>), which
    /// raise a New option above every enabled mod (<see cref="OptionActivation.RaisesAboveEvery"/>). Not for a face, which writes none; null when they
    /// can't be worked out yet (a prop not placed once): the save says why.
    /// </summary>
    internal bool? AddsAttachOverrides(AnimationTimelineSource source, TimelineDocument document, string? rebuildModel)
    {
        if (document.Face != null && !source.Standalone)
            return false;
        try { return !AttachOverrides(source, document, rebuildModel).IsEmpty; }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>The game's own attach table of a race (vanilla: a placed prop's deltas are against it), read once.</summary>
    private AtchTable AtchTableOf(ushort race) => atchTables.GetOrAdd(race, r =>
        AtchTable.Parse(data.GetFile(AtchTable.GamePath(r))?.Data ?? throw new InvalidDataException($"The game has no attach table for c{r:D4}.")));

    /// <summary>
    /// Whether a save of <paramref name="document"/> bakes <paramref name="source"/>'s base motion with the header it has, not the file's: a motion
    /// from Blender, and another race's motion (Load as different race), whose header names the race it was made for.
    /// </summary>
    internal static bool KeepsBaseHeader(AnimationTimelineSource source, TimelineDocument document) =>
        document.Replacement != null || source.LoadedAs is { DonorPath: not null };

    /// <summary>
    /// The file a save's output is checked against (see <see cref="CheckTimelineOutput"/>): <paramref name="file"/>, the one it replaces, else for
    /// another race's motion that race's file, whose entries and other timelines the output takes.
    /// </summary>
    internal static byte[] OutputCheckedAgainst(AnimationTimelineSource source, byte[] file) =>
        source.LoadedAs is { DonorPath: not null } && source.BaseMotion is { } donor ? donor : file;

    /// <summary>
    /// The edited file must differ from the original only in the edited timeline, and in the
    /// motion when the length changed: same entries, every other timeline byte for byte, and a
    /// timeline that reads back cleanly. <paramref name="model"/> is the race a repair names instead
    /// (see <see cref="AnimationBakeRules.RepairedModel"/>); null keeps the original's.
    /// </summary>
    internal static void CheckTimelineOutput(byte[] original, byte[] edited, int entry, byte[] timeline, bool sameMotion, ushort? model = null)
    {
        var before = new AnimationPap(original);
        var after = new AnimationPap(edited);
        if (!before.Entries.SequenceEqual(after.Entries) || after.ModelId != (model ?? before.ModelId) || before.ModelType != after.ModelType)
            throw new InvalidDataException("Saving the timeline changed the animation's entries.");
        if (sameMotion && !before.Havok.AsSpan().SequenceEqual(after.Havok))
            throw new InvalidDataException("Saving the timeline changed the motion.");
        for (var i = 0; i < before.Entries.Length; i++)
        {
            var expected = i == entry ? timeline : before.TimelineBytes(i);
            if (!after.TimelineBytes(i).AsSpan().SequenceEqual(expected))
                throw new InvalidDataException("Saving this timeline changed another timeline in the same file.");
        }
        _ = TmbFile.Parse(after.TimelineBytes(entry));
    }

    /// <summary>
    /// The added files to package. In place, a file the collection already resolves to the same
    /// bytes (an import saved before) is left as it is rather than packaged twice; when a mod
    /// provides it, it is listed as reused, with that mod, so undoing the edit that added it waits for this one.
    /// <c>Owners</c> holds the copies mapped beside their original: those whose original the
    /// edited animation's mod maps itself. Every other file is mapped with the animation.
    /// <c>Copies</c> holds those whose original the mod maps to several files (see <see cref="OwnCopies"/>).
    /// <c>Aliases</c> are the <paramref name="aliases"/> whose file is packaged (see <see cref="KeptAliases"/>); they are
    /// not read from the collection, since each is its file's bytes at another path.
    /// In place, <paramref name="ownFiles"/> (library files copied into the mod) go by the mod alone, whatever the collection gives: one
    /// every option that maps the animation maps already is left as it is (reused, from this mod), any other is packaged (see <see cref="Owned"/>).
    /// </summary>
    private async Task<(IReadOnlyDictionary<string, byte[]> Files, List<(string GamePath, string Mod)> Reused, IReadOnlyDictionary<string, string> Owners,
            IReadOnlyDictionary<string, AnimationCommitService.AddedCopies> Copies, IReadOnlyDictionary<string, string> Aliases)>
        AddedFilesAsync(AnimationCapture capture, AnimationDestination destination, AnimationResource edited,
            IReadOnlyDictionary<string, byte[]> added, IReadOnlyDictionary<string, string>? beside,
            IReadOnlyDictionary<string, Func<byte[], byte[]>>? rebuild, IReadOnlyDictionary<string, string>? aliases,
            IReadOnlySet<string>? ownFiles, CancellationToken token)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var reused = new List<(string GamePath, string Mod)>();
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        var copies = new Dictionary<string, AnimationCommitService.AddedCopies>(StringComparer.Ordinal);
        // The mod's meta.json as it is now, read once for every library file copied in, off the framework thread; the save then goes on
        // where it was, as the steps after this one expect.
        System.Text.Json.Nodes.JsonObject? ownMeta = null;
        if (destination == AnimationDestination.InPlace && edited.ModRoot is { } ownRoot && ownFiles != null && added.Keys.Any(ownFiles.Contains))
        {
            var onFramework = framework.IsInFrameworkUpdateThread;
            ownMeta = await Task.Run(() => ModMetadata.ReadV4ModMetadata(ownRoot), token);
            if (onFramework)
                await framework.RunOnFrameworkThread(() => { });
        }
        foreach (var (gamePath, bytes) in added)
        {
            if (!AnimationCommitService.AddedGamePath(gamePath)) throw new InvalidDataException($"{gamePath} can't be added to the mod.");
            if (destination == AnimationDestination.InPlace && ownFiles?.Contains(gamePath) == true)
            {
                if (Owned(gamePath, ownMeta, edited, reused))
                    continue;
            }
            else if (destination == AnimationDestination.InPlace)
            {
                try
                {
                    var (resource, _) = await resources.ReadAsync(capture.CollectionId, gamePath, token);
                    if (Given(gamePath, bytes, resource, edited, reused))
                        continue;
                }
                catch (FileNotFoundException) { }
                // A copy follows its original's options (a toggle that turns the original off turns it off too).
                if (beside?.GetValueOrDefault(gamePath) is { } original && AnimationDependencies.SafeGamePath(original) &&
                    edited.ModRoot is { } root && ModMetadata.ModMapsGamePath(root, original))
                {
                    try
                    {
                        var (provider, _) = await resources.ReadAsync(capture.CollectionId, original, token);
                        if (provider.ModDirectory == edited.ModDirectory && provider.ModRoot is { } providerRoot &&
                            PathRules.SamePhysicalPath(providerRoot, root))
                        {
                            var own = OwnCopies(root, original, provider.ResolvedPath, rebuild?.GetValueOrDefault(gamePath),
                                problem => log.Warning($"{gamePath}: {problem}"));
                            owners[gamePath] = original;
                            if (own != null)
                                copies[gamePath] = own;
                        }
                    }
                    // Unreadable, the copy is simply mapped with the animation.
                    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
                }
            }
            result[gamePath] = bytes;
        }
        return (result, reused, owners, copies, KeptAliases(aliases, added, result));
    }

    /// <summary>
    /// In place: whether the collection already gives <paramref name="gamePath"/> as <paramref name="bytes"/>
    /// (<paramref name="current"/>, an import or prop copy saved before), so it is left as it is; listed in
    /// <paramref name="reused"/> with that mod when a mod provides it. A mod providing a different file there is refused.
    /// </summary>
    internal static bool Given(string gamePath, byte[] bytes, AnimationResource current, AnimationResource edited, List<(string GamePath, string Mod)> reused)
    {
        if (current.Hash == AnimationPap.Hash(bytes))
        {
            if (current.ModDirectory is { } mod) reused.Add((gamePath, mod));
            return true;
        }
        if (current.ModDirectory != null)
            throw new IOException(current.ModDirectory == edited.ModDirectory
                ? $"This mod already has a different {gamePath}. Choose Create new mod."
                : $"Another mod already provides {gamePath}. Choose Create new mod.");
        return false;
    }

    /// <summary>
    /// In place: whether the mod holds <paramref name="gamePath"/>, a library file copied in, where the animation plays already: every
    /// option that maps <paramref name="edited"/> maps it, to any file (<paramref name="meta"/>, the mod's meta.json as it is now). Then it
    /// is left as it is and listed in <paramref name="reused"/> with this mod. What the collection gives there doesn't count: another mod's
    /// same file would leave this mod without it. Nothing is refused: a copy's content-named path can't hold other bytes, and the mod's
    /// options that don't play the animation keep what they map there (see <see cref="ModMetadata.AddAnimationResourceMappings"/>).
    /// When only some of those options map it, the save writes its own copy for the others, and the file the rest map is listed in
    /// <paramref name="reused"/> too: the animation still plays it there, so undoing the save that added it waits for this one.
    /// </summary>
    internal static bool Owned(string gamePath, System.Text.Json.Nodes.JsonObject? meta, AnimationResource edited, List<(string GamePath, string Mod)> reused)
    {
        var (some, every) = ModMetadata.OwnerContainersMap(meta, edited.GamePath, gamePath);
        if (some && edited.ModDirectory is { } mod) reused.Add((gamePath, mod));
        return every;
    }

    /// <summary>
    /// The <paramref name="aliases"/> to save: those whose file is <paramref name="packaged"/>. One whose file the
    /// collection already gives (a save made before) stays as that save mapped it. Each must share an
    /// <paramref name="added"/> file and be no added path itself.
    /// </summary>
    internal static ImmutableDictionary<string, string> KeptAliases(IReadOnlyDictionary<string, string>? aliases,
        IReadOnlyDictionary<string, byte[]> added, IReadOnlyDictionary<string, byte[]> packaged)
    {
        var kept = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var (alias, target) in aliases ?? ImmutableDictionary<string, string>.Empty)
        {
            if (!AnimationCommitService.AddedGamePath(alias) || !added.ContainsKey(target) || added.ContainsKey(alias))
                throw new InvalidDataException($"{alias} can't be added to the mod.");
            if (packaged.ContainsKey(target))
                kept[alias] = target;
        }
        return kept.ToImmutable();
    }

    /// <summary>
    /// For a copy made from <paramref name="resolved"/>, the file the mod maps <paramref name="original"/> to
    /// in the options in use: when the mod maps it to other files in other options too (a "Gold" and a
    /// "Silver" effect), the copy is mapped only where the original is that file, and each other file gets
    /// a copy of its own made by <paramref name="rebuild"/>, at the same game path. A file no copy can be
    /// made from gets none: there the timeline's copy is missing, never another option's. Options that
    /// don't map the original get no copy, as before. Null when the mod maps the original to one file,
    /// or the one in use isn't among its files.
    /// </summary>
    internal static AnimationCommitService.AddedCopies? OwnCopies(string root, string original, string resolved,
        Func<byte[], byte[]>? rebuild, Action<string> skipped)
    {
        var mapped = ModMetadata.AnimationMappedFiles(root, original);
        if (mapped.Count < 2 || mapped.FirstOrDefault(file => PathRules.SamePhysicalPath(Path.Combine(root, file), resolved)) is not { } from)
            return null;
        var others = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in mapped.Where(file => !string.Equals(file, from, StringComparison.OrdinalIgnoreCase)))
        {
            if (rebuild == null)
            {
                skipped($"no copy can be made from {file}, so the options using it get none.");
                continue;
            }
            try
            {
                var path = Path.GetFullPath(Path.Combine(root, file));
                var info = new FileInfo(path);
                if (!PathRules.IsPathWithin(path, root) || !info.Exists || info.Length > AnimationPap.MaxFileSize)
                    throw new IOException($"{file} is missing or can't be read.");
                others[file] = rebuild(File.ReadAllBytes(path));
            }
            // Another option's file may be anything; one that can't be copied must not keep the edit from saving.
            catch (Exception e) when (e is not OperationCanceledException)
            {
                skipped($"no copy could be made from {file} ({e.Message}), so the options using it get none.");
            }
        }
        return new AnimationCommitService.AddedCopies(from, others);
    }
}
