using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Models;

namespace InstantEdit.Services.Animations;

internal sealed partial class AnimationEditService
{
    /// <summary>What an All races save reports once it ends.</summary>
    internal const string SavedForEveryRace = "Saved for every race.";

    /// <summary>Why <paramref name="edited"/> can't be saved for every race, or null when it can (see <see cref="RaceCopies.Unavailable"/>).</summary>
    internal string? RaceCopiesUnavailable(AnimationResource edited, bool holdsOthers, bool newMotion) =>
        RaceCopies.Unavailable(edited.GamePath, holdsOthers, newMotion, catalog.PapTable, RaceCopies.Races);

    /// <summary>
    /// Whether an earlier All races save left copies of <paramref name="edited"/>: its option maps a file of the copies' folder at
    /// another path the races load, or the file itself is one. Saving such a clip goes on saving for every race, so the copies don't go stale.
    /// </summary>
    internal Task<bool> HasRaceCopiesAsync(AnimationResource edited) => Task.Run(() =>
    {
        if (RaceCopies.IsCopy(edited.RelativePath))
            return true;
        if (edited is not { ModRoot: { } root, RelativePath: { } own } || catalog.PapTable is not { } table || !RaceCopies.InCommonFolder(edited.GamePath))
            return false;
        try
        {
            return table.Files(edited.GamePath, RaceCopies.Races)
                .Any(file => file.Path != edited.GamePath && ModMetadata.OptionMappedFiles(root, edited.GamePath, own, file.Path).Any(RaceCopies.IsCopy));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.Debug(e, "Could not look for earlier race copies.");
            return false;
        }
    });

    /// <summary>
    /// What an All races save of <paramref name="source"/> does with each file the races load (see <see cref="RaceCopies"/>),
    /// as the collection gives them now. Reads every file, so it runs off the framework thread.
    /// </summary>
    internal Task<RaceCopyPlan> RaceCopyPlanAsync(AnimationTimelineSource source, IReadOnlyCollection<string> excluded, IEnumerable<Motion.MotionLayer> layers,
        SkeletonStandard? repair, CancellationToken token) =>
        RaceCopyPlanAsync(source.Capture.CollectionId, source.Resource, source.FileModel,
            RaceCopies.MovedBones(AnimationBones.Kept(source.Clip, excluded), layers, excluded), repair, token);

    private async Task<RaceCopyPlan> RaceCopyPlanAsync(Guid collection, AnimationResource edited, string? fileModel, IReadOnlyCollection<string> kept,
        SkeletonStandard? repair, CancellationToken token)
    {
        var table = catalog.PapTable ?? throw new InvalidDataException("The game's load table couldn't be read.");
        var files = table.Files(edited.GamePath, RaceCopies.Races);
        var sources = new Dictionary<string, RaceFileSource>(StringComparer.Ordinal);
        var standards = new Dictionary<ushort, ImmutableArray<StandardSkeleton>>();
        foreach (var (path, _) in files)
        {
            if (path == edited.GamePath)
                continue;
            AnimationResource? given = null;
            try { given = (await resources.ReadAsync(collection, path, token)).Resource; }
            catch (FileNotFoundException) { }
            var option = OptionMappedFiles(edited, path);
            sources[path] = new(given, option.Count > 0, given is { ModDirectory: { } mod, RelativePath: { } relative } && mod == edited.ModDirectory &&
                option.Contains(relative.Replace('\\', '/').TrimStart('/'), StringComparer.OrdinalIgnoreCase));
        }
        foreach (var race in files.Select(file => file.Path).Append(edited.GamePath).Select(RaceCopies.RaceOf).Distinct())
            standards[race] = await skeletons.StandardsForAsync(collection, race, token);
        return RaceCopies.Plan(files, edited, fileModel, path => sources[path], race => standards[race], kept, repair);
    }

    /// <summary>Why an All races plan is refused while the mod's meta.json can't be read.</summary>
    internal const string OptionFilesUnread = "Could not read the mod's options. Try again.";

    /// <summary>
    /// The files the edited file's own option maps <paramref name="gamePath"/> to; none outside a mod. Refused (<see cref="OptionFilesUnread"/>)
    /// when meta.json can't be read: reading it as no files would give the mod's own race files a copy over them.
    /// </summary>
    internal static IReadOnlyList<string> OptionMappedFiles(AnimationResource edited, string gamePath)
    {
        if (edited is not { ModRoot: { } root, RelativePath: { } own })
            return [];
        try { return ModMetadata.OptionMappedFiles(root, edited.GamePath, own, gamePath); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            throw new InvalidDataException(OptionFilesUnread, e);
        }
    }

    /// <summary>What an All races save writes besides the edited file: the copies, by the route each takes, and the attach overrides they add.</summary>
    private sealed record RaceCopyBuilds(ImmutableDictionary<string, byte[]> Outputs, ImmutableDictionary<string, byte[]> Added, ImmutableArray<AtchManipulation> Manipulations)
    {
        /// <summary>Each copy built for its race, by game path, whichever route it takes (a bending prop's clips are baked from them).</summary>
        public ImmutableDictionary<string, byte[]> Rebuilt { get; init; } = ImmutableDictionary<string, byte[]>.Empty;

        /// <summary>
        /// The file whose option each of <see cref="Outputs"/> is renamed in (game path and mod-relative file): another option mapping
        /// the same file keeps it (see <see cref="AnimationCommitService.PrepareAsync"/>).
        /// </summary>
        public ImmutableDictionary<string, (string GamePath, string File)> Owners { get; init; } = ImmutableDictionary<string, (string, string)>.Empty;

        /// <summary>The races (model codes) whose copy couldn't take its penetration from the edited file and solved it again.</summary>
        public ImmutableArray<string> Unkept { get; init; } = [];
    }

    /// <summary>The skeleton <paramref name="source"/>'s layers were made on: its rebuild's, else the clip's own; null while it is unknown.</summary>
    private static SkeletonDescription? EditedOn(AnimationTimelineSource source) => source.Rebuild?.Target.Skeleton ?? source.Clip.Resolution?.Selected?.Skeleton;

    /// <summary>
    /// Builds <paramref name="plan"/>'s copies one after another, each for its race on its own skeleton, from the edited file: in place, a copy of a path the
    /// mod maps goes through the rename route and any other is added beside the edited file; in a new mod every copy is added, and the mod's own other files come along.
    /// One that fails stops the save before anything is written. Each copy's timeline is <paramref name="documentFor"/> its game path, with that
    /// file's facial motions' lengths from <paramref name="framesFor"/>, on the copy's own motion. <paramref name="solved"/> is the edited
    /// file as built on the clip's own skeleton, null when it was built on another: each copy takes its penetration bones from it
    /// (<see cref="RaceCopies.KeptBones"/>), else solves them again.
    /// </summary>
    private async Task<RaceCopyBuilds> BuildRaceCopiesAsync(AnimationBakeRequest request, AnimationTimelineSource source,
        Func<string, TimelineDocument> documentFor, Func<string, IReadOnlyDictionary<string, int>?> framesFor, RaceCopyPlan plan,
        AnimationDependencyManifest manifest, byte[] edited, AnimationTimelineBuild? solved, sbyte blendHint, CancellationToken token)
    {
        var outputs = ImmutableDictionary<string, byte[]>.Empty;
        var added = ImmutableDictionary<string, byte[]>.Empty;
        var manipulations = ImmutableArray.CreateBuilder<AtchManipulation>();
        var rebuilt = ImmutableDictionary<string, byte[]>.Empty;
        var owners = ImmutableDictionary<string, (string GamePath, string File)>.Empty;
        var unkept = ImmutableArray.CreateBuilder<string>();
        foreach (var file in plan.Files)
        {
            if (file.Action == RaceFileAction.Kept && file.InEditedMod && AnimationBakeRules.IsCopy(request.Destination))
                outputs = outputs.SetItem(file.GamePath, manifest.Files[file.GamePath]);
            if (file.Action != RaceFileAction.Rebuild)
                continue;
            token.ThrowIfCancellationRequested();
            var model = $"c{file.Race:D4}";
            Status = "Rebuilding for " + AnimationBones.RaceName(model);
            var copy = RaceCopies.CopyRequest(request, file, EditedOn(source), blendHint);
            var work = Path.Combine(journals.DirectoryFor(request.Id), "race-" + model);
            try
            {
                var (kept, failed) = await KeptMotionAsync(copy, source, file, model, solved, work, token);
                if (kept != null)
                    copy = copy with { Timeline = copy.Timeline! with { Kept = kept } };
                if (failed)
                    unkept.Add(model);
                // The copy's own path gives its attach overrides the races that play it; its own layers are the ones its skeleton holds.
                var built = await BuildTimelineAsync(copy, source with { Resource = source.Resource with { GamePath = file.GamePath } }, edited,
                    documentFor(file.GamePath) with { Motion = copy.Timeline!.Motion }, framesFor(file.GamePath), work, token, placeProps: true, status: _ => { });
                if (request.Destination == AnimationDestination.InPlace && file.InEditedMod)
                {
                    outputs = outputs.SetItem(file.GamePath, built.Bytes);
                    owners = owners.SetItem(file.GamePath, (source.Resource.GamePath, source.Resource.RelativePath!));
                }
                else
                    added = added.SetItem(file.GamePath, built.Bytes);
                rebuilt = rebuilt.SetItem(file.GamePath, built.Bytes);
                manipulations.AddRange(built.Manipulations);
            }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException or ArgumentException)
            {
                throw new InvalidDataException(AnimationBones.RebuildFailedNote(model, e.Message), e);
            }
            finally
            {
                try { if (Directory.Exists(work)) Directory.Delete(work, true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Debug(e, "Could not remove a race copy's work folder."); }
            }
        }
        return new(outputs, added, [.. manipulations.Distinct()]) { Rebuilt = rebuilt, Owners = owners, Unkept = unkept.ToImmutable() };
    }

    /// <summary>
    /// What <paramref name="copy"/> takes from the edited file's own result <paramref name="solved"/>: its penetration bones
    /// (<see cref="RaceCopies.KeptBones"/>), decoded rebuilt for <paramref name="file"/>'s race on its standard. Null when it keeps none,
    /// or without that result; <c>Failed</c> when it has bones to keep but the result couldn't be read, so its penetration is solved again.
    /// </summary>
    private async Task<(KeptMotion? Kept, bool Failed)> KeptMotionAsync(AnimationBakeRequest copy, AnimationTimelineSource source, RaceFile file, string model,
        AnimationTimelineBuild? solved, string work, CancellationToken token)
    {
        if (solved == null || file.Target is not { } target || copy.Timeline is not { } timeline)
            return (null, false);
        var bones = RaceCopies.KeptBones(timeline.Motion, target.Skeleton);
        if (bones.IsEmpty)
            return (null, false);
        if (source.Clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
            return (null, true);
        try
        {
            var skeleton = (await resources.ReadSkeletonAsync(copy.Capture.CollectionId, selected.Source, token)).Bytes;
            Directory.CreateDirectory(work);
            // No fingerprint to check: the build's names the edited clip's binding, which an Edit again's base motion may number apart from it.
            var clip = await baker.DecodeAsync(solved.Bytes, skeleton, source.MotionClip with { BindingFingerprint = "" }, copy.Capture,
                work, _ => { }, token, () => CheckIdentityOnFramework(copy.Capture, true), new RaceRebuild(model, target));
            return (new KeptMotion(clip, bones), false);
        }
        // The copy still saves, its penetration solved again; the save's message names its race.
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException or ArgumentException)
        {
            log.Warning(e, "Could not read the edited file's penetration for the {Model} copy, so it is solved again.", model);
            return (null, true);
        }
    }

    /// <summary>The other half's plan (see <see cref="OtherHalfCopiesAsync"/>), with its clip, its skeleton and its file, which the copies are built from.</summary>
    private sealed record OtherHalf(RaceCopyPlan Plan, AnimationClip Clip, SkeletonCandidate Selected, byte[] Bytes, AnimationResource Resource);

    /// <summary>
    /// What an All races save of <paramref name="source"/> does with the other half's files (see <see cref="OtherHalfCopiesAsync"/>), as the collection
    /// gives them now, every race in; null when that half stays as it is. Reads files, so it runs off the framework thread.
    /// </summary>
    internal async Task<RaceCopyPlan?> OtherHalfPlanAsync(AnimationTimelineSource source, IReadOnlyCollection<string> excluded, SkeletonStandard? repair,
        CancellationToken token) =>
        (await OtherHalfAsync(source, excluded, repair, token))?.Plan;

    /// <summary>The other half for <see cref="OtherHalfCopiesAsync"/> and <see cref="OtherHalfPlanAsync"/>: its plan before any race is left out.</summary>
    private async Task<OtherHalf?> OtherHalfAsync(AnimationTimelineSource source, IReadOnlyCollection<string> excluded, SkeletonStandard? chosenRepair,
        CancellationToken token)
    {
        var capture = source.Capture;
        if ((source.Startup ? capture.Clip : capture.Startup) is not { } half || half.GamePath == source.Resource.GamePath || source.Resource.ModDirectory == null ||
            !RaceCopies.InCommonFolder(half.GamePath))
            return null;
        var (resource, bytes) = await resources.ReadAsync(capture.CollectionId, half.GamePath, token);
        if (resource.ModDirectory != source.Resource.ModDirectory || HoldsOthers(new AnimationPap(bytes), half.BindingIndex))
            return null;
        // The file as it is now: a save since the capture changed its binding, which the bake compares with the clip's.
        var fingerprint = await framework.RunOnFrameworkThread(() => AnimationRuntime.InspectPap(bytes).GetValueOrDefault(half.BindingIndex, string.Empty));
        var clip = (half.Resolution is { State: SkeletonResolutionState.Matched } ? half
            : half with { Resolution = await skeletons.ResolveAsync(capture.CollectionId, half, bytes, capture.LoadedResourcePaths, null, null, token) }) with { BindingFingerprint = fingerprint };
        if (clip.Resolution is not { State: SkeletonResolutionState.Matched, Selected: { } selected })
            throw new InvalidDataException("The other half of this animation has no matching skeleton.");
        var pap = new AnimationPap(bytes);
        var fileModel = pap.ModelType == 0 ? AnimationSkeletonIndex.ModelCode(pap.ModelId) : null;
        var plan = await RaceCopyPlanAsync(capture.CollectionId, resource, fileModel, AnimationBones.Kept(clip, excluded), chosenRepair, token);
        return new(plan, clip, selected, bytes, resource);
    }

    /// <summary>
    /// The other half of a loop and its startup for an All races save, when the edited mod provides it from a file of its own: a plan over its own path,
    /// since its borrowing can differ, and each copy a plain rebuild with no layers. Nothing for a clip with no other half, one in the same file, one outside
    /// <c>bt_common</c>, or one whose file holds other animations, which a new header race would warp: that half stays as it is.
    /// <paramref name="chosenRepair"/> is the standard the Skeleton choice repairs onto, null for none. A half the collection plays as its twin
    /// (<see cref="SilentTwinMeta.SilentTwinProblem"/>, reading meta.json through the save's <paramref name="metas"/>) refuses the save before any bake.
    /// </summary>
    private async Task<(RaceCopyPlan? Plan, RaceCopyBuilds? Builds)> OtherHalfCopiesAsync(AnimationBakeRequest request, AnimationTimelineSource source,
        SkeletonStandard? chosenRepair, IReadOnlySet<ushort>? skipRaces, Dictionary<string, System.Text.Json.Nodes.JsonObject?> metas, CancellationToken token)
    {
        var capture = request.Capture;
        if (await OtherHalfAsync(source, request.ExcludedBones, chosenRepair, token) is not { } other)
            return (null, null);
        // Sounds and effects Off: copies built from the half's twin would have no sounds or effects.
        if (SilentTwinMeta.SilentTwinProblem([other.Resource], metas) is { } off)
            throw new InvalidOperationException(off);
        var (clip, selected, bytes) = (other.Clip, other.Selected, other.Bytes);
        var plan = RaceCopies.Without(other.Plan, skipRaces);
        var outputs = ImmutableDictionary<string, byte[]>.Empty;
        var added = ImmutableDictionary<string, byte[]>.Empty;
        // The half's own option: its copies renamed in place go only into the containers that map the half's file.
        var owners = ImmutableDictionary<string, (string GamePath, string File)>.Empty;
        var skeleton = (await resources.ReadSkeletonAsync(capture.CollectionId, selected.Source, token)).Bytes;
        var races = await RaceRestsAsync(capture, token);
        var plain = request with
        {
            ExcludedBones = [],
            Timeline = request.Timeline! with { DurationSeconds = null, Motion = [], Cuts = null, CutSounds = null, Links = null },
        };
        if (AnimationBakeRules.IsCopy(request.Destination))
            foreach (var file in plan.Files.Where(file => file.Action == RaceFileAction.Kept && file.InEditedMod))
                outputs = outputs.SetItem(file.GamePath, (await resources.ReadAsync(capture.CollectionId, file.GamePath, token)).Bytes);
        foreach (var file in plan.Files.Where(file => file.Action == RaceFileAction.Rebuild))
        {
            token.ThrowIfCancellationRequested();
            var model = $"c{file.Race:D4}";
            Status = "Rebuilding for " + AnimationBones.RaceName(model);
            var work = Path.Combine(journals.DirectoryFor(request.Id), "race-half-" + model);
            byte[] built = bytes;
            try
            {
                Directory.CreateDirectory(work);
                if (file.Target != null)
                    built = (await baker.BakeAsync(bytes, skeleton, clip, RaceCopies.CopyRequest(plain, file), work, _ => { }, token,
                        () => CheckIdentityOnFramework(capture, true), races)).Bytes;
            }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException or ArgumentException)
            {
                throw new InvalidDataException(AnimationBones.RebuildFailedNote(model, e.Message), e);
            }
            finally
            {
                try { if (Directory.Exists(work)) Directory.Delete(work, true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Debug(e, "Could not remove a race copy's work folder."); }
            }
            if (request.Destination == AnimationDestination.InPlace && file.InEditedMod)
            {
                outputs = outputs.SetItem(file.GamePath, built);
                owners = owners.SetItem(file.GamePath, (other.Resource.GamePath, other.Resource.RelativePath!));
            }
            else
                added = added.SetItem(file.GamePath, built);
        }
        return (plan, new(outputs, added, []) { Owners = owners });
    }
}
