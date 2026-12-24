using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Preview;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// The one place the Timeline calls a mutating method of the playback, the preview mod and the Live display, and writes each
/// call into the trace. Each method logs the call, then makes it as given and returns or throws what the service does. The trace
/// reads its owner's playback state through <paramref name="state"/>.
/// </summary>
internal sealed class PlaybackPort(TimelineSession session, Func<TraceState>? state = null)
{
    private int calls;

    public PlaybackTrace Trace { get; } = new(state: state);

    /// <summary>Every logged call so far, for the facts cache: jobs call from worker threads.</summary>
    public int Calls => Volatile.Read(ref calls);

    /// <summary>
    /// The playback's play; <paramref name="ownedReplay"/> for the rules' own target only, never a game animation's (design 5.6);
    /// <paramref name="pausedAt"/>, a paused clip played again after a redraw, paused at that clip time in the same call (cells 6, 8);
    /// <paramref name="fromZero"/>, a play that starts its clip at 0 also right after a redraw.
    /// </summary>
    public bool Play(ushort timeline, string? fingerprint = null, ushort? expectedIndex = null, bool face = false, ushort? actorIndex = null,
        bool ownedReplay = false, float? pausedAt = null, bool fromZero = false, [CallerMemberName] string site = "")
    {
        Log("Play", site, PlaybackCallText.Play(timeline, Trace.Stand(fingerprint), actorIndex ?? expectedIndex, face, pausedAt));
        var played = session.Playback.Play(timeline, fingerprint, expectedIndex, face, actorIndex, ownedReplay, pausedAt, fromZero);
        // Under Live the new play's control takes the shown copy now, not a frame later (never logged, as ShowDisplay).
        if (played)
            session.MotionDisplay?.TakePlayed();
        return played;
    }

    public bool Pause(bool holdSounds = true, [CallerMemberName] string site = "")
    {
        Log("Pause", site, PlaybackCallText.Pause(holdSounds));
        return session.Playback.Pause(holdSounds);
    }

    public bool Resume([CallerMemberName] string site = "")
    {
        Log("Resume", site);
        return session.Playback.Resume();
    }

    /// <summary>The playback's seek; <paramref name="user"/> for the user's own (the paused mirror's after the playhead moved), which a redraw doesn't stop moving the held time.</summary>
    public bool Seek(float seconds, string fingerprint, [CallerMemberName] string site = "", bool user = false)
    {
        Log("Seek", site, PlaybackCallText.Seek(seconds, Trace.Stand(fingerprint)));
        return session.Playback.Seek(seconds, fingerprint, user);
    }

    /// <summary>The body playing under a face moved with the play group (AnimationPlayback.SeekUnder).</summary>
    public bool SeekUnder(float seconds, string fingerprint, [CallerMemberName] string site = "")
    {
        Log("SeekUnder", site, PlaybackCallText.Seek(seconds, Trace.Stand(fingerprint)));
        return session.Playback.SeekUnder(seconds, fingerprint);
    }

    public bool SetSpeed(float speed, [CallerMemberName] string site = "")
    {
        Log("SetSpeed", site, PlaybackCallText.SetSpeed(speed));
        return session.Playback.SetSpeed(speed);
    }

    /// <summary>The playback plays the clip again after a redraw itself from now on: the rules let go of it while it plays on (design 5.6).</summary>
    public void GiveReplayBack([CallerMemberName] string site = "")
    {
        Log("GiveReplayBack", site);
        session.Playback.GiveReplayBack();
    }

    public void StopPlayback([CallerMemberName] string site = "")
    {
        Log("StopPlayback", site);
        session.Playback.Stop();
    }

    /// <summary>The preview mod's show; the revision it registered, which a conditional stop names (<see cref="StopModIf"/>).</summary>
    public Task<AnimationPreviewRevision> ShowMod(ushort index, ImmutableDictionary<string, byte[]> files, string manipulations, CancellationToken token,
        [CallerMemberName] string site = "")
    {
        Log("ShowMod", site, PlaybackCallText.ShowMod(index, files.Count), job: true);
        return session.Preview.ShowAsync(index, files, manipulations, token);
    }

    public Task StopMod([CallerMemberName] string site = "")
    {
        Log("StopMod", site, job: true);
        return session.Preview.StopAsync();
    }

    /// <summary>The preview mod's removal only while it still shows <paramref name="shown"/>, decided under its gate: whether it removed it (phase 4 Task 8).</summary>
    public Task<bool> StopModIf(AnimationPreviewRevision shown, [CallerMemberName] string site = "")
    {
        Log("StopModIf", site, job: true);
        return session.Preview.StopIfAsync(shown);
    }

    public Task<string?> Redraw(ushort index, CancellationToken token, [CallerMemberName] string site = "")
    {
        Log("Redraw", site, PlaybackCallText.Redraw(index), job: true);
        return session.Preview.RedrawAsync(index, token);
    }

    /// <summary><see cref="MotionLiveDisplay.Start"/>; false, with nothing logged, without a display.</summary>
    public bool StartDisplay(ushort actorIndex, string fingerprint, IEnumerable<string> alsoAccepted, MotionClip decoded, ImmutableArray<MotionLayer> layers,
        ImmutableArray<string> excluded = default, MotionCuts? cuts = null, int length = 0, float? savedDuration = null, bool baseDiffers = false,
        SkeletonDescription? playedOn = null, ImmutableArray<short> playedTracks = default, bool sameRace = false, MotionLinkSet? links = null,
        ImmutableArray<short> ownTracks = default, TransitionGuides? guides = null, [CallerMemberName] string site = "")
    {
        if (session.MotionDisplay is not { } display)
            return false;
        Log("StartDisplay", site, PlaybackCallText.StartDisplay(actorIndex, Trace.Stand(fingerprint)));
        return display.Start(actorIndex, fingerprint, alsoAccepted, decoded, layers, excluded, cuts, length, savedDuration, baseDiffers, playedOn,
            playedTracks, sameRace, links, ownTracks, guides);
    }

    /// <summary><see cref="MotionLiveDisplay.Show"/>, every frame under Live: forwarded, never logged.</summary>
    public void ShowDisplay(ImmutableArray<MotionLayer> layers, ImmutableArray<string> excluded = default, MotionCuts? cuts = null, int length = 0,
        MotionLinkSet? links = null, TransitionGuides? guides = null) =>
        session.MotionDisplay?.Show(layers, excluded, cuts, length, links, guides);

    /// <summary><see cref="MotionLiveDisplay.Stop"/>; nothing, with nothing logged, without a display.</summary>
    public void StopDisplay([CallerMemberName] string site = "")
    {
        if (session.MotionDisplay is not { } display)
            return;
        Log("StopDisplay", site);
        display.Stop();
    }

    // An explicit interface implementation's site comes with its interface's name: only the method's is kept.
    private void Log(string name, string site, string args = "", bool job = false)
    {
        Trace.Call(name, site[(site.LastIndexOf('.') + 1)..], args, job);
        Interlocked.Increment(ref calls);
    }
}
