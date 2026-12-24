using System.Collections.Immutable;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.PenumbraMods;
using InstantEdit.Studio.Models;

namespace InstantEdit.Services.Animations;

/// <summary>
/// The character a mod's files are opened and saved with (Apply preset to a mod), read once for many files: who it is, its collection and what it has
/// loaded, which ranks the skeletons a clip is matched to. A save checks that it is still there.
/// </summary>
internal sealed record ModFileActor(ushort Index, ulong ActorId, long Address, Guid Collection, string CollectionName,
    ImmutableArray<string> Loaded, ImmutableDictionary<string, ImmutableArray<string>> Aliases);

/// <summary>
/// What a mod's animation file holds: its clip's length and the layers an earlier edit saved it with, which <paramref name="LayersStay"/> in the motion
/// when they can't come back outside the Timeline; or why it can't be edited (<paramref name="Problem"/>).
/// </summary>
internal sealed record ModAnimationInfo(float Seconds, ImmutableArray<(MotionLayerKind Kind, string Name)> Layers, bool LayersStay, string? Problem)
{
    public static ModAnimationInfo Unusable(string problem, float seconds = 0) => new(seconds, [], false, problem);
}

internal sealed partial class AnimationEditService
{
    internal const string ModFileBusy = "Another edit is running.";
    internal const string ModFileProp = "Has a bending prop";
    internal const string ModFileSeveral = "Holds several animations";
    internal const string ModFileNoSkeleton = "No matching skeleton";

    /// <summary>The body animations of the mod at <paramref name="modRoot"/> (<see cref="ModAnimationList"/>). Reads files: off the framework thread.</summary>
    internal ImmutableArray<ModAnimationGroup> ModAnimations(string modRoot)
    {
        var table = catalog.PapTable;
        return ModAnimationList.Read(ModMetadata.LoadV4ModMetadata(modRoot), TimelineNameOf,
            path => table is null ? [] : table.PlayedBy(path, RaceInfo.PlayableCodes), SilentTwinMeta.SameFileIn(modRoot));
    }

    private string TimelineNameOf(string key) => catalog.FindKey(key)?.Name is { Length: > 0 } name ? name : AnimationLibrary.TimelineName(key);

    /// <summary>The character at <paramref name="index"/> as mod files are opened with it; throws when it or its collection can't be read.</summary>
    internal async Task<ModFileActor> ModFileActorAsync(ushort index, CancellationToken token)
    {
        var actor = await framework.RunOnFrameworkThread(() => AnimationRuntime.Identity(objects[index]))
            ?? throw new InvalidOperationException("Couldn't read your character.");
        var collection = await penumbra.GetCollectionTargetAsync(actor.Index)
            ?? throw new InvalidOperationException("Couldn't read your character's collection.");
        token.ThrowIfCancellationRequested();
        var paths = await penumbra.GetResourcePathsAsync(actor.Index);
        return new ModFileActor(actor.Index, actor.ActorId, actor.Address, collection.Id, collection.Name,
            paths?.Values.SelectMany(p => p).Distinct(StringComparer.Ordinal).ToImmutableArray() ?? [],
            paths?.ToImmutableDictionary(pair => pair.Key, pair => pair.Value.ToImmutableArray(), StringComparer.OrdinalIgnoreCase)
                ?? ImmutableDictionary<string, ImmutableArray<string>>.Empty);
    }

    // A mod file's clip as a capture of the character playing it would give it, with what an earlier edit saved it with.
    private sealed record ModClip(AnimationCapture Capture, bool Startup, byte[] Bytes, int Entry,
        (AnimationEditJournal Journal, string GamePath, bool Returns)? Saved);

    /// <summary>
    /// The clip of <paramref name="file"/> that plays <paramref name="key"/>, for <paramref name="actor"/>. Its reads take the mod's own file, so the
    /// caller sets <see cref="AnimationResources.ModFile"/> first. A problem instead when the file holds no single clip for it, or no skeleton fits.
    /// </summary>
    private async Task<(ModClip? Clip, float Seconds, string? Problem)> ModClipAsync(ModFileActor actor, PinnedModFile file, string key, CancellationToken token)
    {
        var (resource, bytes) = await resources.ReadAsync(actor.Collection, file.GamePaths[0], token);
        var pap = new AnimationPap(bytes);
        var timeline = catalog.FindKey(key);
        if (ModAnimationList.BodyClip([.. pap.Entries.Select(entry => (entry.Name, entry.Face != 0))],
                name => timeline != null ? name == timeline.Key || name == timeline.Key.Split('/')[^1] : name == key.Split('/')[^1]) is not { } at)
            return (null, 0, ModFileSeveral);
        var entry = pap.Entries[at];
        var model = pap.ModelType == 0 ? AnimationSkeletonIndex.ModelCode(pap.ModelId) : null;
        await keptLayers.WaitAsync(token);
        // The path an earlier edit saved the file at, whose layers come back there; else the one of the race the motion is made for.
        var saved = SavedModLayers(Recovery, file.GamePaths, resource.Hash);
        var gamePath = saved?.GamePath ?? file.GamePaths.FirstOrDefault(path => model != null && AnimationSkeletonIndex.ModelFromPath(path) == model) ?? file.GamePaths[0];
        resource = resource with { GamePath = gamePath };
        var (fingerprint, seconds) = await framework.RunOnTick(() =>
        {
            token.ThrowIfCancellationRequested();
            return (AnimationRuntime.InspectPap(bytes).GetValueOrDefault(entry.Binding, string.Empty),
                AnimationRuntime.InspectPapDurations(bytes).GetValueOrDefault(entry.Binding));
        }, delayTicks: 1, cancellationToken: token);
        var identity = AnimationSkeletonIndex.SourceIdentity([gamePath], model);
        var race = RaceFit.Code(model) ?? ModAnimationList.RaceOf(gamePath) ?? 101;
        var clip = new AnimationClip(gamePath, entry.Name, entry.Binding, 0, timeline?.Id ?? 0, AnimationSkeletonIndex.BaseSkeletonPath(race),
            BindingFingerprint: fingerprint,
            SourceContext: $"{actor.Collection}:{resource.Hash}:{resource.ResolvedPath}:{identity.MappingFingerprint}:{identity.CanonicalModel}",
            SourceIdentity: identity, Duration: seconds, IsLoop: timeline?.Loop ?? key.EndsWith("_loop", StringComparison.OrdinalIgnoreCase));
        var aliases = actor.Aliases.ToDictionary(pair => pair.Key, pair => pair.Value.ToHashSet(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);
        var match = await skeletons.ResolveAsync(actor.Collection, clip, bytes, actor.Loaded, aliases, null, token);
        if (match is not { State: SkeletonResolutionState.Matched, Selected: not null })
            return (null, seconds, ModFileNoSkeleton);
        clip = clip with { Resolution = match };
        // The Timeline opens a startup beside its loop, so an edit of one is saved as a startup's.
        var startup = ModAnimationList.IsStartup(key);
        var capture = new AnimationCapture($"mod:{file.ModDirectory}:{file.RelativePath}:{entry.Binding}", actor.ActorId, actor.Address, actor.Collection,
            actor.CollectionName, TimelineNameOf(key), clip, startup ? clip : null, [gamePath], [resource], DateTime.UtcNow, false,
            LoadedResourcePaths: actor.Loaded, ResourceAliases: actor.Aliases, ActorIndex: actor.Index);
        return (new ModClip(capture, startup, bytes, pap.EntryIndex(entry.Name, entry.Binding), saved), seconds, null);
    }

    /// <summary>
    /// The newest finished edit that saved the mod file with <paramref name="hash"/> mapped at <paramref name="gamePaths"/>, the game path it saved it at,
    /// and whether its layers come back without the Timeline open: not those that follow a partner, nor an edit that cut sounds, moved
    /// props' own motion, placed stroke sounds or was made on another race's motion. Those stay in the motion as saved.
    /// </summary>
    internal static (AnimationEditJournal Journal, string GamePath, bool Returns)? SavedModLayers(IEnumerable<AnimationEditJournal> recovery,
        IReadOnlyList<string> gamePaths, string hash)
    {
        foreach (var journal in recovery)
        {
            if (EditAgainProblem(journal) != null || journal.Request.Timeline is not { Face: null } edit)
                continue;
            var wrote = journal.Files.FirstOrDefault(file => HoldsLayers(edit, file) && file.AfterHash == hash &&
                gamePaths.Contains(file.GamePath, StringComparer.OrdinalIgnoreCase));
            if (wrote != null)
                return (journal, wrote.GamePath, edit is { CutSounds: null, PropMotion: null, StrokeHits: null, AsRace: null } && !edit.Motion.Any(MotionLinks.Tracked));
        }
        return null;
    }

    /// <summary>What <paramref name="file"/> holds for the timeline <paramref name="key"/>, or why it can't be edited. Nothing in game changes.</summary>
    internal async Task<ModAnimationInfo> InspectModFileAsync(ModFileActor actor, PinnedModFile file, string key, CancellationToken token)
    {
        AnimationResources.ModFile = file;
        try
        {
            var (clip, seconds, problem) = await ModClipAsync(actor, file, key, token);
            if (clip == null)
                return ModAnimationInfo.Unusable(problem!, seconds);
            var document = TimelineConvert.Read(TmbFile.Parse(new AnimationPap(clip.Bytes).TimelineBytes(clip.Entry)), TimelineDocument.MotionFrames(seconds));
            if (!SlotsHeld(document).IsEmpty)
                return ModAnimationInfo.Unusable(ModFileProp, seconds);
            return clip.Saved is { } saved
                ? new ModAnimationInfo(seconds, [.. saved.Journal.Request.Timeline!.Motion.Select(layer => (layer.Kind, layer.Name))], !saved.Returns, null)
                : new ModAnimationInfo(seconds, [], false, null);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return ModAnimationInfo.Unusable("The file is missing"); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            log.Warning(e, $"Could not read {file.RelativePath}.");
            return ModAnimationInfo.Unusable("The file can't be read");
        }
    }

    /// <summary>
    /// Saves <paramref name="file"/> with the timeline <paramref name="edit"/> makes of it, as one of <paramref name="batch"/>'s saves: read and written
    /// as the mod's own file whether or not its option is on, at every place the mod maps it. The layers an earlier edit saved it with are there again
    /// first (<see cref="SavedModLayers"/>). Null once saved, else why it wasn't. Redraws nothing: the caller does once, after the last file.
    /// </summary>
    internal async Task<string?> EditModFileAsync(ModFileActor actor, PinnedModFile file, string key,
        Func<AnimationTimelineSource, CancellationToken, Task<TimelineDocument>> edit, Guid batch, CancellationToken token)
    {
        AnimationResources.ModFile = file;
        AnimationTimelineSource source;
        TimelineDocument document;
        try
        {
            var (clip, _, problem) = await ModClipAsync(actor, file, key, token);
            if (clip == null)
                return problem;
            source = await LoadTimelineAsync(clip.Capture, clip.Startup, token);
            if (source.Document is not { } read)
                return source.ReadOnlyReason ?? "This timeline can't be edited.";
            if (!SlotsHeld(read).IsEmpty)
                return ModFileProp;
            if (clip.Saved is { Returns: true } saved)
                try { source = await WithEditAgainAsync(saved.Journal, source, token); }
                // Its motion from before is gone or the file moved on: its layers stay in the motion.
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    log.Warning(e, $"Could not bring back the layers {file.RelativePath} was saved with.");
                }
            document = await edit(source, token);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return "The file is missing."; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            log.Warning(e, $"Could not edit {file.RelativePath}.");
            return e.Message;
        }
        Guid? id;
        Task job;
        // A read or play the Timeline is in the middle of ends within moments: worth a few tries before this file is given up.
        for (var tries = 1; ; tries++)
        {
            // Started and taken in one framework call, so another edit can't come between the two.
            (id, job) = await framework.RunOnFrameworkThread(() =>
            {
                var started = EditTimeline(source, document, AnimationDestination.InPlace, "", ImmutableDictionary<string, byte[]>.Empty, batch: batch, modFile: file);
                return (started, started == null ? Task.CompletedTask : work);
            });
            if (id != null || tries == 20)
                break;
            await Task.Delay(250, token);
        }
        if (id is not { } own)
            return ModFileBusy;
        using (token.Register(Cancel))
            await job;
        return LastResult is { } result && result.Id == own ? result.Success ? null : result.Message : "The save didn't finish.";
    }

    /// <summary>Redraws the character so it plays a mod's files as just saved or undone.</summary>
    internal Task RedrawForModFilesAsync(ushort actor) => animationMods.RedrawAnimationAsync(actor);
}
