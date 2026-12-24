using System.Collections.Concurrent;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;

namespace InstantEdit.Services.Animations;

internal sealed partial class AnimationEditService
{
    // The game's own changes of posture, which natural blends follow. The changes of a sitting or lying pose have no way back, so they go both ways.
    private static readonly (string Key, string Name, bool Back)[] Transitions =
    [
        ("event_base/event_base_ground_start", "sit-down", false),
        ("event_base/event_base_ground_end", "get-up", false),
        ("event_base/event_base_chair_start", "sit-down", false),
        ("event_base/event_base_chair_end", "get-up", false),
        ("emote/bed_liedown_start", "lie-down", false),
        ("emote/bed_liedown_end", "get-up", false),
        ("emote/s_pose01_start", "pose change", true),
        ("emote/s_pose02_start", "pose change", true),
        ("emote/j_pose01_start", "pose change", true),
        ("emote/j_pose02_start", "pose change", true),
        ("emote/j_pose03_start", "pose change", true),
        ("emote/l_pose01_start", "pose change", true),
    ];

    private sealed record TransitionClip(string Name, bool Back, string Race, MotionClip Clip);

    // Each race's clips and the guides made of them for a skeleton, read once a session; a load that got nothing isn't kept.
    private readonly ConcurrentDictionary<string, Lazy<Task<TransitionClip[]>>> transitionClips = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Race, string Skeleton), TransitionGuides> transitionGuides = [];

    /// <summary>
    /// The game's own sit-downs, get-ups and lie-downs of <paramref name="race"/> on <paramref name="skeleton"/>, whatever mods replace them.
    /// Those that can't be read or put on it are left out, all of them without a race; throws when none could be read. Null for a skeleton
    /// without a person's body.
    /// </summary>
    public async Task<TransitionGuides?> TransitionGuidesAsync(string? race, SkeletonDescription skeleton, AnimationCapture capture, CancellationToken token)
    {
        if (TransitionBody.Of(skeleton) == null)
            return null;
        if (race == null)
            return TransitionGuides.Of(skeleton, []);
        if (transitionGuides.TryGetValue((race, skeleton.Fingerprint), out var made))
            return made;
        var loading = transitionClips.GetOrAdd(race, key => new(() => Task.Run(() => LoadTransitionsAsync(key, capture, lifetime.Token))));
        TransitionClip[] clips;
        try { clips = await loading.Value.WaitAsync(token).ConfigureAwait(false); }
        catch when (loading.Value.IsCompleted && !loading.Value.IsCompletedSuccessfully)
        {
            transitionClips.TryRemove(new(race, loading));
            throw;
        }
        if (clips.Length == 0)
        {
            transitionClips.TryRemove(new(race, loading));
            throw new InvalidDataException("Could not read the game's sit-downs and get-ups.");
        }
        return await Task.Run(() =>
        {
            var onto = MotionHold.Resting(skeleton);
            var fitted = new List<(string Name, bool Back, MotionClip Clip)>();
            foreach (var clip in clips)
            {
                try { fitted.Add((clip.Name, clip.Back, MotionAppend.Fit(onto, clip.Clip, !string.Equals(clip.Race, race, StringComparison.OrdinalIgnoreCase), token))); }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    log.Debug(error, "Could not use the game's {Name} for natural blends on this skeleton.", clip.Name);
                }
            }
            return transitionGuides.GetOrAdd((race, skeleton.Fingerprint), TransitionGuides.Of(skeleton, fitted)!);
        }, token).ConfigureAwait(false);
    }

    /// <summary><see cref="TransitionGuidesAsync"/>, or none of them when they can't be read: a save or an append goes on, blending directly between postures.</summary>
    private async Task<TransitionGuides?> TransitionGuidesOrNoneAsync(string? race, SkeletonDescription skeleton, AnimationCapture capture, CancellationToken token)
    {
        try { return await TransitionGuidesAsync(race, skeleton, capture, token).ConfigureAwait(false); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            log.Warning(error, "Could not read the game's transitions; blends between postures are direct.");
            return TransitionGuides.Of(skeleton, []);
        }
    }

    private async Task<TransitionClip[]> LoadTransitionsAsync(string race, AnimationCapture capture, CancellationToken token)
    {
        var table = PapTable;
        var clips = new List<TransitionClip>();
        // One after the other: each takes a share of every frame while it is sampled.
        foreach (var (key, name, back) in Transitions)
        {
            var asked = $"chara/human/{race}/animation/a0001/bt_common/{key}.pap";
            var path = table?.Resolve(asked) ?? asked;
            try
            {
                var pap = await resources.ReadGameAsync(path, token).ConfigureAwait(false) ?? throw new FileNotFoundException("The game has no such animation.");
                var clip = await DecodePapAsync(pap, path, null, capture, skeleton => resources.ReadGameAsync(skeleton, token), _ => { }, token).ConfigureAwait(false);
                clips.Add(new TransitionClip(name, back, PapRace(new AnimationPap(pap), path), clip));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                log.Debug(error, "Could not read {Path} for natural blends.", path);
            }
        }
        return [.. clips];
    }
}
