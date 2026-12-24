using InstantEdit.Services.Animations.Preview;

/// <summary>
/// Phase 4 Task 9 (c), (d) and Task 10 (b), (c): the clip time a paused playback holds, on a seek and on the playback's own replay after a
/// redraw, and what that replay plays (<see cref="PlaybackHold"/>). AnimationPlayback decides it there: the playback needs the game, the seam doesn't.
/// </summary>
internal static class PlaybackHoldFixture
{
    public static void Run(Action<bool, string> check)
    {
        // (c), ruling 2026-11-28: a redraw took the clip off the actor and nothing played it again. For a play the Timeline replays itself (owned),
        // the user's scrub still moves the held time, so the replay comes back paused at the scrubbed frame, the playhead staying there; a seek
        // nobody made (the mirror's after its frame was forgotten, the play group's) moves none, so the replay comes back at the time held before.
        check(PlaybackHold.Sought(1.5f, paused: true, away: true, owned: true, user: true, seconds: 2f) == 2f &&
              PlaybackHold.Sought(null, paused: true, away: true, owned: true, user: true, seconds: 2f) == 2f,
            "playback hold: the user's scrub of a paused clip while a redraw has it off the actor moves the held time [phase 4 Task 9 (c); ruling 2026-11-28]");
        check(PlaybackHold.Sought(1.5f, paused: true, away: true, owned: true, user: false, seconds: 2f) == 1.5f &&
              PlaybackHold.Sought(null, paused: true, away: true, owned: true, user: false, seconds: 2f) == null,
            "playback hold: a seek nobody made (the mirror's, the play group's) while a redraw has the Timeline's clip off the actor moves no held time [phase 4 Task 9 (c)]");
        // Review F1: a clip the playback replays itself (the loader's, paused in the play group) is replayed at its held time and sought by nothing
        // after; the group's seek while its body is away (the user's scrub in the group) moves its held time, as before the gate.
        check(PlaybackHold.Sought(1.5f, paused: true, away: true, owned: false, user: false, seconds: 2f) == 2f,
            "playback hold: the play group's seek of a paused loader's clip whose body a redraw took moves its held time, which the playback replays it at [phase 4 Task 9 (c); review F1]");
        // A paused seek once the clip played again holds the time sought, whoever made it, also before its controls bind (review F2); playing,
        // nothing is held. Each argument decides a case of its own (review F4: a swapped pair fails one).
        check(PlaybackHold.Sought(1.5f, paused: true, away: false, owned: true, user: false, seconds: 2f) == 2f &&
              PlaybackHold.Sought(null, paused: true, away: false, owned: false, user: true, seconds: 2f) == 2f &&
              PlaybackHold.Sought(null, paused: false, away: false, owned: true, user: true, seconds: 2f) == null &&
              PlaybackHold.Sought(null, paused: false, away: true, owned: true, user: true, seconds: 2f) == null &&
              PlaybackHold.Sought(1.5f, paused: false, away: true, owned: false, user: false, seconds: 2f) == 1.5f,
            "playback hold: a paused seek of a clip that plays holds the time sought, before its controls bind too; playing, nothing is held [review F2; control]");
        // The paused mirror's seek is the user's once the playhead moved since the frame last sought or a scrub runs; after the frame was forgotten
        // (-1) it only puts the pose back on the playhead.
        check(PlaybackHold.UserSeek(scrubbing: false, lastSought: 30) && PlaybackHold.UserSeek(scrubbing: true, lastSought: -1) &&
              !PlaybackHold.UserSeek(scrubbing: false, lastSought: -1),
            "playback hold: the paused mirror's seek is the user's after a step or a scrub, not after the frame last sought was forgotten [phase 4 Task 9 (c)]");
        // Phase 4 Task 10 (b), and Task 9 (d) with it: the playback's own replay of a paused clip after a redraw (Resume(Session)) pauses in the
        // play's own call (as the rules' paused replays, Play's pausedAt) at the time held before the redraw, which no pause's reading of the
        // game's start of the clip replaces any more; at the clip's start with none held; playing, it plays.
        check(PlaybackHold.Replays(7, owned: false, face: false, away: true, paused: true, held: 1.5f) == new OwnReplay(7, false, false, 1.5f, false) &&
              PlaybackHold.Replays(7, owned: false, face: false, away: true, paused: true, held: null) == new OwnReplay(7, false, false, 0f, false),
            "playback hold: the playback's own paused replay after a redraw pauses at the time held before it in the play's own call [phase 4 Task 10 (b); Task 9 (d)]");
        check(PlaybackHold.Replays(7, owned: false, face: false, away: true, paused: false, held: null) == new OwnReplay(7, false, false, null, false),
            "playback hold: the playback's own replay of a playing clip plays it [phase 4 Task 10 (b); control]");
        // (c) A face played over a body clip in one session: the body clip goes back under the face as its base, and the face plays again
        // over it, the playback's (paused at its held time), or the rules' when the face is the Timeline's own.
        check(PlaybackHold.Replays(7, owned: false, face: true, away: true, paused: true, held: 1.5f) == new OwnReplay(7, true, true, 1.5f, false) &&
              PlaybackHold.Replays(7, owned: false, face: true, away: true, paused: false, held: null) == new OwnReplay(7, true, true, null, false),
            "playback hold: after a redraw the playback plays the body clip again under the face it played over it, and the face over it [phase 4 Task 10 (c)]");
        check(PlaybackHold.Replays(7, owned: true, face: true, away: true, paused: true, held: 1.5f) == new OwnReplay(7, true, false, null, false),
            "playback hold: under the Timeline's own face the playback puts the body clip back, and leaves the face to the rules [phase 4 Task 10 (c)]");
        // Review F2: a face played in the frame the body came back (a stop's or the poll's let go) kept the release: the body clip goes back under
        // it, and that face doesn't play twice.
        check(PlaybackHold.Replays(7, owned: false, face: true, away: false, paused: true, held: 1.5f) == new OwnReplay(7, true, false, null, true) &&
              PlaybackHold.Replays(7, owned: false, face: true, away: false, paused: false, held: null) == new OwnReplay(7, true, false, null, true),
            "playback hold: a face played again before the playback's replay gets its body clip back under it, not a second play [phase 4 Task 10 (c); review F2]");
        // Review round 3: the face slot is emptied under the body clip only while no face plays over it yet (owned or not, away); a face played
        // since the body went (owned or not, not away) keeps it.
        check(PlaybackHold.Replays(7, owned: false, face: true, away: true, paused: false, held: null) is { KeepsFace: false } &&
              PlaybackHold.Replays(7, owned: true, face: true, away: true, paused: false, held: null) is { KeepsFace: false } &&
              PlaybackHold.Replays(7, owned: false, face: true, away: false, paused: false, held: null) is { KeepsFace: true } &&
              PlaybackHold.Replays(7, owned: true, face: true, away: false, paused: true, held: 1.5f) == new OwnReplay(7, true, false, null, true),
            "playback hold: a face played again since the body went keeps the face slot under its body clip; one not played yet gets it emptied [phase 4 Task 10 (c); review round 3]");
        check(PlaybackHold.Replays(7, owned: true, face: false, away: true, paused: true, held: 1.5f) == null &&
              PlaybackHold.Replays(0, owned: false, face: true, away: true, paused: true, held: 1.5f) == null &&
              PlaybackHold.Replays(0, owned: false, face: false, away: true, paused: false, held: null) == null,
            "playback hold: nothing to replay for the Timeline's own body clip or the actor's own base [phase 4 Task 10; control]");
    }
}
