using InstantEdit.Models;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;

namespace InstantEdit.Services.Animations;

internal sealed partial class AnimationEditService
{
    /// <summary>
    /// The other half of the edited clip's no-target pair as a save writes it (see <see cref="NoTargetPairs"/>): its game path, its bytes, and in place
    /// whether it is written over the file the edited option maps there (<paramref name="Renames"/>, with that file as the collection gives it,
    /// <paramref name="Current"/> and <paramref name="CurrentBytes"/>) or added beside the edited file.
    /// </summary>
    private sealed record NoTargetPairWrite(string GamePath, byte[] Bytes, bool Renames, AnimationResource Current, byte[] CurrentBytes);

    /// <summary>
    /// What a save of <paramref name="source"/> writes for the other half of its emote's no-target pair, from <paramref name="built"/>, the edited
    /// file as saved: that file read as the edited one was (through the actor's collection, or for another race's motion that race's file, found
    /// as its own was), with the saved motion and header race and its own timeline. Only when it fits (<see cref="NoTargetPairs.Fits"/>), and in
    /// place only where an All races save would write a copy (<see cref="RaceCopies.Classify"/>); otherwise the note saying it keeps its own.
    /// Its path is the file the load table gives the actor's race for the pair's key (<see cref="NoTargetPairs.PairPath"/>). In place it is written
    /// over the option's own file only when nothing else could still give that file after the rename (<see cref="CanRenamePair"/>).
    /// Nothing for a clip without a pair, an expression, a face or a save that kept the motion, and none with a note when <paramref name="written"/>
    /// holds its path already.
    /// </summary>
    private async Task<(NoTargetPairWrite? Write, string Note)> NoTargetPairAsync(AnimationTimelineSource source, TimelineDocument document,
        AnimationTimelineBuild built, AnimationDestination destination, Func<string, bool> written, CancellationToken token)
    {
        if (source.Standalone || document.Face != null || destination == AnimationDestination.Library)
            return (null, "");
        string? path = null;
        var kept = "";
        try
        {
            var actorRace = source.LoadedAs?.Actor ?? AnimationSkeletonIndex.ModelFromPath(AnimationCatalog.BaseSkeleton(source.Capture.LoadedResourcePaths));
            path = NoTargetPairs.PairPath(source.Resource.GamePath, key => catalog.FindKey(key) != null, actorRace,
                catalog.PapTable is { } table ? table.Resolve : null);
            if (path == null || !NoTargetPairs.MotionChanged(source.Pap, built.Bytes))
                return (null, "");
            kept = " " + NoTargetPairs.KeptNote(NoTargetPairs.Name(NoTargetPairs.Key(path)!,
                key => catalog.FindKey(key)?.Name is { Length: > 0 } name ? name : null));
            if (written(path) || native.UnavailableReason != null)
                return (null, kept);
            var collection = source.Capture.CollectionId;
            var (current, bytes) = await resources.ReadAsync(collection, path, token);
            // In place, as an All races save treats a race's file: the edited option's own file there is written over, a path it doesn't map
            // gets the pair beside the edited file, and a path it maps that something else gives stays.
            var renames = false;
            if (destination == AnimationDestination.InPlace)
            {
                var option = OptionMappedFiles(source.Resource, path);
                renames = current is { ModDirectory: { } mod, RelativePath: { } relative } && mod == source.Resource.ModDirectory &&
                    option.Contains(relative.Replace('\\', '/').TrimStart('/'), StringComparer.OrdinalIgnoreCase);
                if (RaceCopies.Classify(new RaceFileSource(current, option.Count > 0, renames)) != RaceFileAction.Rebuild ||
                    renames && !CanRenamePair(current, source.Resource, path))
                    return (null, kept);
            }
            // Another race's motion keeps that race's own timeline there (its effects are that race's), found as its file was.
            var from = bytes;
            if (source.LoadedAs is { DonorPath: not null, Actor: var actor, Race: var asRace } && RaceFit.Code(asRace) is { } race)
                from = (await resources.ReadAsync(collection, RaceLoads.Plan(path, actor, race, false, false, catalog.PapTable).DonorPath ?? path, token)).Bytes;
            var pair = new AnimationPap(from);
            var binding = source.Clip.BindingIndex;
            var (pairSeconds, savedSeconds) = await framework.RunOnFrameworkThread(() =>
                (AnimationRuntime.InspectPapDurations(from).TryGetValue(binding, out var own) ? own : (float?)null,
                 AnimationRuntime.InspectPapDurations(built.Bytes).TryGetValue(binding, out var saved) ? saved : (float?)null));
            static int? Frames(float? seconds) => seconds is { } length ? TimelineDocument.MotionFrames(length) : null;
            if (!NoTargetPairs.Fits(pair, binding, Frames(pairSeconds), Frames(savedSeconds), NoTargetPairs.TimingChanged(document)))
                return (null, kept);
            return (new NoTargetPairWrite(path, NoTargetPairs.Build(from, built.Bytes), renames, current, bytes), "");
        }
        // The pair is a courtesy: one that can't be read or written never keeps the edit from saving.
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or ArgumentException or
                                      UnauthorizedAccessException)
        {
            log.Warning(e, "Could not write {GamePath} with the saved motion, so it keeps its own.", path ?? source.Resource.GamePath);
            return (null, kept);
        }
    }

    /// <summary>
    /// Whether an in-place save may write the pair over <paramref name="current"/>, the file the edited option maps at <paramref name="pairPath"/>, as
    /// the commit writes over a file: a mod file it may replace, not read-only, and given there only by the options that map the edited file
    /// (<paramref name="edited"/>) to its own file, or by their Sounds and effects switch. Another container giving the same file (an Extras option)
    /// would keep it after the rename, and the path would then not resolve to the pair. Throws when the file or meta.json can't be read.
    /// </summary>
    internal static bool CanRenamePair(AnimationResource current, AnimationResource edited, string pairPath) =>
        AnimationResources.CanReplace(current) && edited.RelativePath != null && (File.GetAttributes(current.ResolvedPath) & FileAttributes.ReadOnly) == 0 &&
        ModMetadata.OnlyOwnerOptionsMap(current.ModRoot!, edited.GamePath, edited.RelativePath, pairPath, current.RelativePath!);
}
