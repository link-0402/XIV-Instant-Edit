namespace InstantEdit.Services.Animations.Preview;

/// <summary>
/// The clip time a paused <see cref="AnimationPlayback"/> holds (its session's hold), as the playback decides it on a seek and on its own
/// replay after a redraw, and what that replay plays, apart from the game so a test can drive it (phase 4 Task 9 (c), (d); Task 10 (b), (c)).
/// </summary>
internal static class PlaybackHold
{
    /// <summary>
    /// The held time after a seek to <paramref name="seconds"/>: paused, the time sought, also before the clip's controls bind (the hold puts it
    /// on them then, review F2); playing, the hold as it was. While a redraw has the clip off the actor and nothing played it again
    /// (<paramref name="away"/>), only the user's seek (<paramref name="user"/>: a scrub, a step, the frame field, back to the start) moves it,
    /// so the replay comes back at the scrubbed frame; a seek nobody made (the paused mirror's after its frame was forgotten, the play group's)
    /// leaves the time held before the redraw (phase 4 Task 9 (c), ruling 2026-11-28). Only for a play the Timeline replays itself
    /// (<paramref name="owned"/>): the playback replays any other at its held time and nothing seeks it again, so the play group's seek, the
    /// only one such a clip gets, holds as before (review F1).
    /// </summary>
    public static float? Sought(float? held, bool paused, bool away, bool owned, bool user, float seconds) => paused && (!(away && owned) || user) ? seconds : held;

    /// <summary>
    /// Whether the paused mirror's seek is the user's: the playhead moved since the frame last sought (a scrub, a step, the frame field, back
    /// to the start), or a scrub runs; not when the frame last sought was forgotten (<paramref name="lastSought"/> -1) and the mirror only puts
    /// the pose back on the playhead.
    /// </summary>
    public static bool UserSeek(bool scrubbing, int lastSought) => scrubbing || lastSought >= 0;

    /// <summary>
    /// What the playback plays again itself once the body is back after a redraw (its own replay), from its session: <paramref name="released"/>
    /// the base override the redraw took (0: the actor's own, which the game plays again itself), <paramref name="owned"/> the last play the
    /// Timeline's (its rules replay it), <paramref name="face"/> that play a face over the body clip, <paramref name="away"/> nothing played
    /// since the body went (a face played meanwhile keeps the release, and only gets its body clip back under it: review F2),
    /// <paramref name="paused"/> and <paramref name="held"/> its pause and held clip time. Null when it plays nothing (phase 4 Task 10 (b), (c);
    /// Task 9 (d)).
    /// </summary>
    public static OwnReplay? Replays(ushort released, bool owned, bool face, bool away, bool paused, float? held)
    {
        if (released == 0 || owned && !face)
            return null;
        var replays = !face || !owned && away;
        return new OwnReplay(released, face, face && replays, paused && replays ? held ?? 0 : null, face && !away);
    }
}

/// <summary>
/// The playback's own replay after a redraw (<see cref="PlaybackHold.Replays"/>). <paramref name="Body"/>: the body clip played again.
/// <paramref name="Under"/>: it goes back under a face as its base, the face's play kept as the session's (its clip, binding and hold).
/// <paramref name="Face"/>: the playback plays that face again over it; not the Timeline's own face, which its rules play again.
/// <paramref name="PausedAt"/>: the last play paused at this clip time in its own call, as the rules' paused replays: the time held before
/// the redraw (it wins over any the game's start of the clip shows), the clip's start with none; null while it plays.
/// <paramref name="KeepsFace"/>: a face already plays again over it (played since the body went), so the body clip leaves the face slot as it is.
/// </summary>
internal readonly record struct OwnReplay(ushort Body, bool Under, bool Face, float? PausedAt, bool KeepsFace);
